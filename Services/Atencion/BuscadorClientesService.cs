using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using app_ocr_ai_models.Services.Afiliado;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.Atencion;

// =============================================================================
// ATENCIÓN AL CLIENTE — buscar a una PERSONA y traerla con todo lo que la liga:
// todos sus contratos (vigentes y anteriores, como titular o como dependiente) y,
// de cada contrato, todos sus beneficiarios.
//
// El asesor escribe lo que le dicta el cliente: la cédula, un pasaporte, el nombre,
// el número de contrato o el número de un sobre. Se busca a la persona, no a un
// contrato: Armonix tiene a veces dos o más fichas para la misma cédula, cada una
// con sus contratos, y aquí salen juntas (la misma regla del recorrido de contratos
// de Auditoría: RecorridoContratosService.DocumentoParaBuscar).
//
//   Salud.dbo.Cl03Personas .... por PersonaCedula (IdxCedula), PersonaPasaporte (IdxPasaporte)
//                               o PersonaApellidos (idxApellidos); la base no distingue tildes ni mayúsculas.
//   Salud.dbo.Cl04Contratos ... por ContratoNumero (no es único: va con región y producto).
//   Salud.dbo.Cl05Beneficiarios  los contratos de la persona y los beneficiarios de cada contrato.
//   Salud.dbo.Cl04Contratos.PersonaNumero  los contratos que están a su nombre aunque no sea beneficiaria (contratante).
//   bdd_Salud_Consultas.dbo.Sobre + DatosSobreApp → el paciente y el contrato de un sobre.
//
// Solo lee. Cada consulta va con parámetros del tipo de su columna (un nvarchar
// contra PersonaCedula, que es varchar, anula el índice) y con tope de filas.
// =============================================================================

/// <summary>Cómo se entendió lo que escribió el asesor.</summary>
public sealed record Interpretacion(string Como, string ComoTexto, string Texto, string? Documento = null, string? Documento2 = null,
                                    int? Contrato = null, string? Sobre = null, IReadOnlyList<string>? Palabras = null);

/// <summary>Una persona dentro de un contrato (fila de Cl05 con su nombre).</summary>
public sealed record BeneficiarioHallado(int Persona, string Nombre, string? Documento, string Relacion, bool EsTitular, bool Activo,
                                         DateTime? Inclusion, DateTime? Exclusion, DateTime? Nacimiento)
{
    public int? Edad => BuscadorClientesService.Edad(Nacimiento);
}

/// <summary>Una persona encontrada, con sus fichas de Armonix, sus contratos y los beneficiarios de cada uno.</summary>
public sealed class ClienteHallado
{
    /// <summary>La ficha con la que se abre (la que tiene un contrato activo; si no, la encontrada).</summary>
    public int Persona { get; set; }
    public List<int> Fichas { get; set; } = new();
    public string Nombre { get; set; } = "";
    public string? Documento { get; set; }
    /// <summary>«C.I.», «Pasaporte» o «Documento».</summary>
    public string TipoDocumento { get; set; } = "C.I.";
    public DateTime? Nacimiento { get; set; }
    public int? Edad => BuscadorClientesService.Edad(Nacimiento);
    /// <summary>Sus contratos con las reglas del recorrido (qué es en cada uno, si sigue, desde y hasta cuándo).</summary>
    public RecorridoContratos Recorrido { get; set; } = new();
    /// <summary>Los beneficiarios de cada contrato, por su clave (<see cref="BuscadorClientesService.Clave"/>).</summary>
    public Dictionary<string, List<BeneficiarioHallado>> Beneficiarios { get; set; } = new();
    /// <summary>Cuántos tiene en total cada contrato (se listan hasta <see cref="BuscadorClientesService.MaxBeneficiarios"/>).</summary>
    public Dictionary<string, int> TotalBeneficiarios { get; set; } = new();
    /// <summary>Los contratos que coinciden con lo buscado (por número de contrato o por sobre).</summary>
    public HashSet<string> Coinciden { get; set; } = new();
    public IEnumerable<FilaRecorrido> Salud => Recorrido.Filas.Where(f => f.Clase == "salud")
        .OrderByDescending(f => f.Abierto).ThenByDescending(f => f.Hasta ?? DateTime.MaxValue).ThenByDescending(f => f.Desde);
    public IEnumerable<FilaRecorrido> Servicios => Recorrido.Filas.Where(f => f.Clase != "salud")
        .OrderByDescending(f => f.Abierto).ThenByDescending(f => f.Desde);
    public int Activos => Recorrido.Filas.Count(f => f.Clase == "salud" && f.Abierto);
    /// <summary>Los contratos que están a su nombre (los contrata y los paga) sin ser beneficiario en ellos: el plan de un
    /// hijo, de sus padres. Van aparte de <see cref="Recorrido"/>, que es su historia como paciente.</summary>
    public RecorridoContratos Contrata { get; set; } = new();
    public IEnumerable<FilaRecorrido> SaludContratada => Contrata.Filas.Where(f => f.Clase == "salud")
        .OrderByDescending(f => f.Abierto).ThenByDescending(f => f.Hasta ?? DateTime.MaxValue).ThenByDescending(f => f.Desde);
    public int ActivosContratados => Contrata.Filas.Count(f => f.Clase == "salud" && f.Abierto);
}

public sealed class ResultadoBusqueda
{
    public Interpretacion Como { get; set; } = new("vacio", "", "");
    public List<ClienteHallado> Clientes { get; set; } = new();
    /// <summary>Personas que coinciden (en una búsqueda por nombre puede haber más de una página).</summary>
    public int Total { get; set; }
    /// <summary>Hay más coincidencias que el tope: conviene afinar la búsqueda.</summary>
    public bool Demasiadas { get; set; }
    public int Pagina { get; set; } = 1;
    public int Paginas => Math.Max(1, (int)Math.Ceiling(Total / (double)BuscadorClientesService.PorPagina));
    /// <summary>La base no respondió (VPN, tiempo de espera): no es lo mismo que «no existe».</summary>
    public string? Error { get; set; }
    /// <summary>Qué más se intentó cuando lo primero no dio nada («también como pasaporte»).</summary>
    public List<string> Intentos { get; set; } = new();
    public bool Buscado => Como.Como is not ("vacio" or "corto");

    // Por nombre se busca por tandas: se muestra lo que va saliendo y la pantalla pide el resto sola.
    /// <summary>Falso mientras queden fichas de esos apellidos por revisar.</summary>
    public bool Completa { get; set; } = true;
    public int Revisadas { get; set; }
    public int PorRevisar { get; set; }
    /// <summary>Se escribió un solo apellido y lo llevan demasiadas personas: cuántas. No se listan; hace falta un dato más.</summary>
    public int? ApellidoComun { get; set; }
    /// <summary>Algún apellido pasa del tope de fichas que se revisan.</summary>
    public bool Recortada { get; set; }
}

public sealed class BuscadorClientesService
{
    public const int PorPagina = 10;
    /// <summary>Tope de personas de una búsqueda por nombre: con más, se pide afinar.</summary>
    public const int TopeNombre = 300;
    public const int MaxBeneficiarios = 40;

    /// <summary>Fichas de un mismo apellido que se revisan como máximo (el más común tiene unas 32.000).</summary>
    public const int MaxCandidatos = 40000;
    /// <summary>Fichas por consulta, consultas a la vez y tiempo por pedido de la búsqueda por nombre.</summary>
    private const int Tanda = 800, Paralelo = 3, PresupuestoMs = 3500;

    private readonly IConfiguration _config;
    private readonly IMemoryCache _cache;
    private readonly ILogger<BuscadorClientesService> _log;

    public BuscadorClientesService(IConfiguration config, IMemoryCache cache, ILogger<BuscadorClientesService> log)
    {
        _config = config; _cache = cache; _log = log;
    }

    // ── Entender lo que se escribió (puro: se prueba sin base) ──────────────────────────────────────────────

    public static Interpretacion Interpretar(string? texto)
    {
        var t = Regex.Replace((texto ?? "").Trim(), @"\s+", " ");
        if (t.Length == 0) return new Interpretacion("vacio", "", t);

        // Un sobre: «NA-3011449», con o sin guion. Solo con ese prefijo: «AB123456» es un pasaporte.
        var ms = Regex.Match(t, @"^NA\s*-?\s*(\d{5,9})$", RegexOptions.IgnoreCase);
        if (ms.Success) return new Interpretacion("sobre", "número de sobre", t, Sobre: "NA-" + ms.Groups[1].Value);

        var junto = Regex.Replace(t, @"[\s.\-]", "");
        if (junto.Length > 0 && junto.All(char.IsDigit))
        {
            // Cédula: Armonix la guarda a veces sin su cero inicial; se busca de las dos formas.
            if (junto.Length is 9 or 10)
            {
                var conCero = junto.Length == 9 ? "0" + junto : junto;
                return new Interpretacion("cedula", "cédula", t, Documento: conCero, Documento2: conCero[0] == '0' ? conCero[1..] : null);
            }
            if (junto.Length == 13) return new Interpretacion("cedula", "RUC (se busca también su cédula)", t, Documento: junto[..10], Documento2: junto);
            if (junto.Length <= 8) return new Interpretacion("contrato", "número de contrato", t, Documento: junto, Contrato: int.Parse(junto));
            return new Interpretacion("documento", "documento", t, Documento: junto);
        }

        // Letras y números juntos, sin espacios: un pasaporte u otro documento.
        if (!t.Contains(' ') && t.Any(char.IsDigit) && t.Any(char.IsLetter) && t.Length >= 5)
            return new Interpretacion("documento", "pasaporte u otro documento", t, Documento: t.ToUpperInvariant());

        var palabras = t.Split(' ').Select(p => new string(p.Where(char.IsLetter).ToArray()))
                        .Where(p => p.Length >= 2).Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToList();
        if (palabras.Count == 0 || palabras.Max(p => p.Length) < 3) return new Interpretacion("corto", "", t);
        return new Interpretacion("nombre", "nombre", t, Palabras: palabras);
    }

    public static int? Edad(DateTime? nacimiento)
    {
        if (nacimiento is not DateTime n || n.Year < 1900) return null;
        var hoy = DateTime.Today;
        var e = hoy.Year - n.Year;
        if (n.Date > hoy.AddYears(-e)) e--;
        return e is >= 0 and < 125 ? e : null;
    }

    /// <summary>La llave de un contrato (su número solo no es único: va con región y producto).</summary>
    public static string Clave(string? region, string? producto, int numero) =>
        $"{(region ?? "").Trim().ToUpperInvariant()}|{(producto ?? "").Trim().ToUpperInvariant()}|{numero}";
    public static string Clave(ContratoDePersona c) => Clave(c.Region, c.Producto, c.Numero);

    // ── Buscar ───────────────────────────────────────────────────────────────────────────────────────────

    public async Task<ResultadoBusqueda> BuscarAsync(string? texto, int pagina, CancellationToken ct)
    {
        var r = new ResultadoBusqueda { Como = Interpretar(texto), Pagina = Math.Max(1, pagina) };
        if (!r.Buscado) return r;
        var cs = _config.GetConnectionString("SaludReclamos");
        if (string.IsNullOrWhiteSpace(cs)) { r.Error = "Falta la conexión a Armonix."; return r; }
        try
        {
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync(ct);
            var i = r.Como;
            var personas = new List<int>();
            var coinciden = new HashSet<string>();
            switch (i.Como)
            {
                case "cedula":
                case "documento":
                    personas = await PorDocumentoAsync(cn, i.Documento!, i.Documento2, ct);
                    break;
                case "contrato":
                    (personas, coinciden) = await PorContratoAsync(cn, i.Contrato!.Value, ct);
                    if (personas.Count == 0)
                    {
                        // Un documento corto, de solo números, también puede ser un pasaporte.
                        personas = await PorDocumentoAsync(cn, i.Documento!, null, ct);
                        r.Intentos.Add("también como documento de identidad");
                    }
                    break;
                case "sobre":
                    (personas, coinciden) = await PorSobreAsync(cn, i.Sobre!, ct);
                    break;
                case "nombre":
                    personas = await PorNombreAsync(r, cs, cn, i.Palabras!, ct);
                    break;
            }
            if (i.Como != "nombre") r.Total = personas.Count;
            if (personas.Count > 0) r.Clientes = await ArmarAsync(cn, personas, coinciden, ct);
            if (i.Como != "nombre") r.Total = r.Clientes.Count;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[Atención] No se pudo buscar ({Como}).", r.Como.Como);
            r.Error = "Armonix no respondió. Vuelve a intentarlo en un momento.";
        }
        return r;
    }

    /// <summary>La persona de una ficha, con sus otras fichas de la misma cédula, sus contratos y beneficiarios. Null si no existe.</summary>
    public async Task<ClienteHallado?> ClienteAsync(int persona, CancellationToken ct)
    {
        var cs = _config.GetConnectionString("SaludReclamos");
        if (string.IsNullOrWhiteSpace(cs) || persona <= 0) return null;
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        var l = await ArmarAsync(cn, new List<int> { persona }, new HashSet<string>(), ct);
        return l.FirstOrDefault(c => c.Fichas.Contains(persona));
    }

    // ── Cómo se encuentra a la persona ───────────────────────────────────────────────────────────────────

    private static async Task<List<int>> PorDocumentoAsync(SqlConnection cn, string doc, string? doc2, CancellationToken ct)
    {
        await using var cmd = cn.CreateCommand();
        cmd.CommandTimeout = 20;
        cmd.CommandText = @"
SELECT a.PersonaNumero FROM (SELECT TOP (30) PersonaNumero FROM Salud.dbo.Cl03Personas WITH (NOLOCK) WHERE PersonaCedula IN (@d1, @d2)) a
UNION
SELECT b.PersonaNumero FROM (SELECT TOP (30) PersonaNumero FROM Salud.dbo.Cl03Personas WITH (NOLOCK) WHERE PersonaPasaporte = @d1) b;";
        cmd.Parameters.Add(new SqlParameter("@d1", SqlDbType.VarChar, 30) { Value = doc });
        cmd.Parameters.Add(new SqlParameter("@d2", SqlDbType.VarChar, 30) { Value = (object?)doc2 ?? doc });
        return await EnterosAsync(cmd, ct);
    }

    private static async Task<(List<int>, HashSet<string>)> PorContratoAsync(SqlConnection cn, int numero, CancellationToken ct)
    {
        await using var cmd = cn.CreateCommand();
        cmd.CommandTimeout = 20;
        cmd.CommandText = @"SELECT TOP (20) c.Region, c.CodigoProducto, c.ContratoNumero, c.PersonaNumero
                            FROM Salud.dbo.Cl04Contratos c WITH (NOLOCK) WHERE c.ContratoNumero = @n ORDER BY c.FechaInicioContrato DESC;";
        cmd.Parameters.Add(new SqlParameter("@n", SqlDbType.Int) { Value = numero });
        var personas = new List<int>();
        var claves = new HashSet<string>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            claves.Add(Clave(Convert.ToString(rd[0]), Convert.ToString(rd[1]), Convert.ToInt32(rd[2])));
            if (rd[3] is not DBNull && Convert.ToInt32(rd[3]) is var p and > 0 && !personas.Contains(p)) personas.Add(p);
        }
        return (personas, claves);
    }

    private async Task<(List<int>, HashSet<string>)> PorSobreAsync(SqlConnection salud, string sobre, CancellationToken ct)
    {
        var personas = new List<int>();
        var claves = new HashSet<string>();
        var cs = _config.GetConnectionString("SaludConsultas");
        if (string.IsNullOrWhiteSpace(cs)) return (personas, claves);
        int? paciente = null, numero = null;
        string? region = null, producto = null;
        await using (var cc = new SqlConnection(cs))
        {
            await cc.OpenAsync(ct);
            await using var cmd = cc.CreateCommand();
            cmd.CommandTimeout = 20;
            cmd.CommandText = @"SELECT TOP 1 s.NumeroContrato, s.CodigoRegion, s.CodigoProducto, da.NumeroPersonaPaciente
                                FROM dbo.Sobre s LEFT JOIN dbo.DatosSobreApp da ON da.IdSobre = s.IdSobre WHERE s.NumeroSobre = @s;";
            cmd.Parameters.Add(new SqlParameter("@s", SqlDbType.VarChar, 40) { Value = sobre });
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            if (await rd.ReadAsync(ct))
            {
                numero = rd[0] is DBNull ? null : Convert.ToInt32(rd[0]);
                region = rd[1] is DBNull ? null : Convert.ToString(rd[1])?.Trim();
                producto = rd[2] is DBNull ? null : Convert.ToString(rd[2])?.Trim();
                paciente = rd[3] is DBNull ? null : Convert.ToInt32(rd[3]);
            }
        }
        if (numero is int n && region != null && producto != null) claves.Add(Clave(region, producto, n));
        if (paciente is int p and > 0) personas.Add(p);
        else if (numero is int n2)
        {
            // Un sobre sin paciente registrado (los que no entraron por la App): el titular de su contrato.
            var (titulares, _) = await PorContratoAsync(salud, n2, ct);
            personas.AddRange(titulares);
        }
        return (personas, claves);
    }

    // ── Por nombre: por tandas ───────────────────────────────────────────────────────────────────────────
    //
    // El único índice de nombres de Cl03Personas es por apellidos (idxApellidos) y no lleva los nombres: para saber si
    // «Paredes» es además «Lucía» hay que abrir la ficha de cada Paredes (9.700), y abrir fichas que el servidor no tiene
    // en memoria cuesta unos 3 ms cada una (medido el 1-dic-2026: 26 s la primera vez, 1,2 s la segunda). Una sola
    // consulta se colgaba. Por eso:
    //   1) candidatos: las fichas cuyos apellidos empiezan con cada palabra, o con todo el texto. Solo el índice: 0,2 s.
    //   2) se revisan por tandas (las demás palabras en el nombre completo, y que esté o haya estado en un contrato),
    //      unos segundos por pedido; se devuelve lo hallado hasta ahí y la pantalla pide la continuación sola.
    // Lo revisado queda en memoria 10 minutos: seguir, cambiar de página o repetir la búsqueda no vuelve a consultar.

    private sealed class BusquedaNombre
    {
        public readonly SemaphoreSlim Turno = new(1, 1);
        public bool Iniciada;
        /// <summary>Las fichas por revisar, cada una con la palabra por la que entró (99: por todo el texto).</summary>
        public (int Persona, int Variante)[] Cola = Array.Empty<(int, int)>();
        public int Siguiente;
        public readonly Dictionary<int, (string Ap, string Nom)> Hallados = new();
        public List<int>? Orden;
        public int? ApellidoComun;
        public bool Recortada;
        public bool Completa => Iniciada && (ApellidoComun != null || Siguiente >= Cola.Length || Hallados.Count > TopeNombre);
    }

    private static readonly StringComparer ComoLaBase =
        StringComparer.Create(CultureInfo.GetCultureInfo("es-EC"), CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace);

    private static string Like(string s) => s.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");

    /// <summary>Avanza la búsqueda por nombre lo que da el tiempo de un pedido y devuelve las personas de la página pedida.</summary>
    private async Task<List<int>> PorNombreAsync(ResultadoBusqueda r, string cs, SqlConnection cn, IReadOnlyList<string> palabras, CancellationToken ct)
    {
        var clave = "atn:nombre:" + string.Join(' ', palabras).ToUpperInvariant();
        var b = _cache.GetOrCreate(clave, e => { e.SlidingExpiration = TimeSpan.FromMinutes(10); return new BusquedaNombre(); })!;
        await b.Turno.WaitAsync(ct);
        try
        {
            var reloj = Stopwatch.StartNew();
            if (!b.Iniciada) await CandidatosAsync(cn, b, palabras, ct);
            while (!b.Completa && reloj.ElapsedMilliseconds < PresupuestoMs)
                await RevisarAsync(cs, b, palabras, ct);

            b.Orden ??= b.Hallados.OrderBy(h => h.Value.Ap, ComoLaBase).ThenBy(h => h.Value.Nom, ComoLaBase).ThenBy(h => h.Key)
                                  .Select(h => h.Key).ToList();
            r.Total = Math.Min(b.Orden.Count, TopeNombre);
            r.Demasiadas = b.Orden.Count > TopeNombre;
            r.Completa = b.Completa;
            r.Revisadas = Math.Min(b.Siguiente, b.Cola.Length);
            r.PorRevisar = b.Cola.Length;
            r.ApellidoComun = b.ApellidoComun;
            r.Recortada = b.Recortada;
            r.Pagina = Math.Min(r.Pagina, r.Paginas);
            return b.Orden.Take(TopeNombre).Skip((r.Pagina - 1) * PorPagina).Take(PorPagina).ToList();
        }
        finally { b.Turno.Release(); }
    }

    /// <summary>Paso 1: las fichas cuyos apellidos empiezan con cada palabra (o con todo el texto). Solo lee el índice.</summary>
    private static async Task CandidatosAsync(SqlConnection cn, BusquedaNombre b, IReadOnlyList<string> palabras, CancellationToken ct)
    {
        await using var cmd = cn.CreateCommand();
        cmd.CommandTimeout = 30;
        var variantes = new List<int>();
        var sql = new StringBuilder("SET NOCOUNT ON;\n");
        void Variante(int id, string valor)
        {
            variantes.Add(id);
            cmd.Parameters.Add(new SqlParameter($"@a{id}", SqlDbType.NVarChar, 210) { Value = valor });
            sql.AppendLine($"SELECT TOP (@max) p.PersonaNumero FROM Salud.dbo.Cl03Personas p WITH (NOLOCK, FORCESEEK) WHERE p.PersonaApellidos LIKE @a{id} OPTION (RECOMPILE);");
        }
        // Todo el texto como inicio de los apellidos: «De la Torre», «Paredes Molina». Es lo más preciso: va primero.
        if (palabras.Count > 1) Variante(99, Like(string.Join(' ', palabras)) + "%");
        for (var i = 0; i < palabras.Count; i++)
        {
            // Una palabra de dos letras («de», «la») no sirve como inicio del apellido: abre demasiadas fichas.
            if (palabras[i].Length < 3 && palabras.Count > 1) continue;
            Variante(i, Like(palabras[i]) + "%");
        }
        cmd.Parameters.Add(new SqlParameter("@max", SqlDbType.Int) { Value = MaxCandidatos + 1 });
        cmd.CommandText = sql.ToString();

        var porVariante = new List<(int Variante, List<int> Personas)>();
        await using (var rd = await cmd.ExecuteReaderAsync(ct))
        {
            foreach (var v in variantes)
            {
                var l = new List<int>();
                while (await rd.ReadAsync(ct)) l.Add(rd.GetInt32(0));
                porVariante.Add((v, l));
                if (!await rd.NextResultAsync(ct)) break;
            }
        }
        b.Recortada = porVariante.Any(v => v.Personas.Count > MaxCandidatos);

        // Un apellido solo, y muy común: listar cientos de personas no ayuda a nadie. Se dice cuántas hay y se pide un dato más.
        if (palabras.Count == 1 && porVariante[0].Personas.Count > TopeNombre)
        {
            b.ApellidoComun = Math.Min(porVariante[0].Personas.Count, MaxCandidatos);
            b.Iniciada = true;
            return;
        }

        // Primero lo más preciso (todo el texto) y después cada palabra, de la que menos fichas abre a la que más.
        // Una ficha que entra por dos palabras se revisa una vez: la condición es la misma por cualquiera de las dos.
        var vistas = new HashSet<int>();
        var cola = new List<(int, int)>();
        foreach (var (v, personas) in porVariante.OrderBy(x => x.Variante == 99 ? 0 : 1).ThenBy(x => x.Personas.Count))
            foreach (var p in personas.Take(MaxCandidatos))
                if (vistas.Add(p)) cola.Add((p, v));
        b.Cola = cola.ToArray();
        b.Iniciada = true;
    }

    /// <summary>Paso 2: revisa las siguientes tandas, varias a la vez (cada una en su conexión), y suma lo que cumple.</summary>
    private async Task RevisarAsync(string cs, BusquedaNombre b, IReadOnlyList<string> palabras, CancellationToken ct)
    {
        var tandas = new List<ArraySegment<(int Persona, int Variante)>>();
        var desde = b.Siguiente;
        while (tandas.Count < Paralelo && desde < b.Cola.Length)
        {
            var n = Math.Min(Tanda, b.Cola.Length - desde);
            tandas.Add(new ArraySegment<(int, int)>(b.Cola, desde, n));
            desde += n;
        }
        var hallados = await Task.WhenAll(tandas.Select(t => TandaAsync(cs, t, palabras, ct)));
        foreach (var (persona, ap, nom) in hallados.SelectMany(x => x)) b.Hallados[persona] = (ap, nom);
        b.Siguiente = desde;
        b.Orden = null;
    }

    private static async Task<List<(int Persona, string Ap, string Nom)>> TandaAsync(string cs, ArraySegment<(int Persona, int Variante)> tanda,
                                                                                 IReadOnlyList<string> palabras, CancellationToken ct)
    {
        const string completo = "(ISNULL(p.PersonaApellidos, N'') + N' ' + ISNULL(p.PersonaNombres, N''))";
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        await using var cmd = cn.CreateCommand();
        cmd.CommandTimeout = 40;
        // Quien entró por una palabra tiene que llevar las demás en su nombre completo; quien entró por todo el texto ya cumple.
        var condiciones = new List<string>();
        foreach (var v in tanda.Select(t => t.Variante).Distinct())
        {
            if (v == 99) { condiciones.Add("k.Variante = 99"); continue; }
            var resto = string.Concat(Enumerable.Range(0, palabras.Count).Where(j => j != v).Select(j => $" AND {completo} LIKE @c{j}"));
            condiciones.Add($"(k.Variante = {v}{resto})");
        }
        for (var j = 0; j < palabras.Count; j++)
            cmd.Parameters.Add(new SqlParameter($"@c{j}", SqlDbType.NVarChar, 210) { Value = "%" + Like(palabras[j]) + "%" });
        // Los números de ficha van escritos en la consulta (son enteros que salieron de la base, no texto del asesor).
        var fichas = string.Join(",", tanda.Select(t => $"({t.Persona},{t.Variante})"));
        cmd.CommandText = $@"
SET NOCOUNT ON;
DECLARE @k TABLE (PersonaNumero int NOT NULL PRIMARY KEY, Variante int NOT NULL);
INSERT INTO @k (PersonaNumero, Variante) VALUES {fichas};
SELECT p.PersonaNumero, p.PersonaApellidos, p.PersonaNombres
FROM @k k JOIN Salud.dbo.Cl03Personas p WITH (NOLOCK, FORCESEEK) ON p.PersonaNumero = k.PersonaNumero
WHERE ({string.Join(" OR ", condiciones)})
  AND (EXISTS (SELECT 1 FROM Salud.dbo.Cl05Beneficiarios b WITH (NOLOCK, FORCESEEK) WHERE b.PersonaNumero = p.PersonaNumero)
       OR EXISTS (SELECT 1 FROM Salud.dbo.Cl04Contratos c WITH (NOLOCK, FORCESEEK) WHERE c.PersonaNumero = p.PersonaNumero))
OPTION (RECOMPILE, LOOP JOIN, FORCE ORDER);";
        var l = new List<(int, string, string)>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
            l.Add((rd.GetInt32(0), rd[1] is DBNull ? "" : Convert.ToString(rd[1])!.Trim(), rd[2] is DBNull ? "" : Convert.ToString(rd[2])!.Trim()));
        return l;
    }

    // ── Armar a cada persona: sus fichas, sus contratos y los beneficiarios de cada contrato ─────────────────

    private sealed record FichaPersona(int Numero, string? Cedula, string? Pasaporte, bool? EsCedula, string? Nombres, string? Apellidos, DateTime? Nacimiento)
    {
        public string Nombre => RecorridoContratosService.Nombre($"{Nombres} {Apellidos}".Trim()) ?? $"Persona {Numero}";
        public bool PorNacer => $"{Nombres} {Apellidos}".Contains("POR NACER", StringComparison.OrdinalIgnoreCase);
    }

    private const string ColumnasPersona = "PersonaNumero, PersonaCedula, PersonaPasaporte, PersonaTipoDocumento, PersonaNombres, PersonaApellidos, PersonaFechaNacimiento";

    /// <summary>Las fichas de persona cuyo <paramref name="columna"/> está en la lista (números de persona, cédulas o pasaportes).</summary>
    private static async Task<List<FichaPersona>> FichasAsync(SqlConnection cn, string columna, IEnumerable<int>? enteros, IEnumerable<string>? textos, int largo, CancellationToken ct)
    {
        await using var cmd = cn.CreateCommand();
        cmd.CommandTimeout = 20;
        var lista = enteros != null ? Lista(cmd, "p", enteros) : Lista(cmd, "d", textos ?? Array.Empty<string>(), largo);
        cmd.CommandText = $"SELECT TOP (400) {ColumnasPersona} FROM Salud.dbo.Cl03Personas WITH (NOLOCK) WHERE {columna} IN ({lista});";
        var l = new List<FichaPersona>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
            l.Add(new FichaPersona(rd.GetInt32(0), Texto(rd[1]), Texto(rd[2]), rd[3] is DBNull ? null : Convert.ToBoolean(rd[3]),
                                   Texto(rd[4]), Texto(rd[5]), rd[6] is DBNull ? null : Convert.ToDateTime(rd[6])));
        return l;
    }

    private static string? Texto(object v) => v is DBNull ? null : Convert.ToString(v)?.Trim();

    /// <summary>«@p0, @p1…» con sus parámetros enteros.</summary>
    private static string Lista(SqlCommand cmd, string prefijo, IEnumerable<int> valores)
    {
        var nombres = new List<string>();
        foreach (var v in valores.Distinct())
        {
            var n = $"@{prefijo}{nombres.Count}";
            cmd.Parameters.Add(new SqlParameter(n, SqlDbType.Int) { Value = v });
            nombres.Add(n);
        }
        return nombres.Count == 0 ? "NULL" : string.Join(", ", nombres);
    }

    private static string Lista(SqlCommand cmd, string prefijo, IEnumerable<string> valores, int largo)
    {
        var nombres = new List<string>();
        foreach (var v in valores.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var n = $"@{prefijo}{nombres.Count}";
            cmd.Parameters.Add(new SqlParameter(n, SqlDbType.VarChar, largo) { Value = v });
            nombres.Add(n);
        }
        return nombres.Count == 0 ? "NULL" : string.Join(", ", nombres);
    }

    private async Task<List<ClienteHallado>> ArmarAsync(SqlConnection cn, List<int> personas, HashSet<string> coinciden, CancellationToken ct)
    {
        // 1) Las fichas encontradas y, por su documento, las otras fichas de la misma persona.
        var halladas = await FichasAsync(cn, "PersonaNumero", personas, null, 0, ct);
        var docs = halladas.Select(f => RecorridoContratosService.DocumentoParaBuscar(new DocumentoPersona(f.Cedula, f.Pasaporte, f.EsCedula, $"{f.Nombres} {f.Apellidos}"))).ToList();
        var cedulas = docs.Where(d => d.Documento != null && d.Columna == 'C').SelectMany(d => new[] { d.Documento!, d.OtraForma ?? d.Documento! }).ToList();
        var pasaportes = docs.Where(d => d.Documento != null && d.Columna == 'P').Select(d => d.Documento!).ToList();
        var todas = halladas.ToDictionary(f => f.Numero);
        if (cedulas.Count > 0)
            foreach (var f in await FichasAsync(cn, "PersonaCedula", null, cedulas, 30, ct)) todas.TryAdd(f.Numero, f);
        if (pasaportes.Count > 0)
            foreach (var f in await FichasAsync(cn, "PersonaPasaporte", null, pasaportes, 96, ct)) todas.TryAdd(f.Numero, f);

        // 2) Una persona = las fichas con el mismo documento. Una cédula compartida por demasiadas fichas es de relleno: cada
        //    ficha encontrada queda sola. Una ficha POR NACER nunca se junta a otra.
        string LlaveDe(FichaPersona f)
        {
            var d = RecorridoContratosService.DocumentoParaBuscar(new DocumentoPersona(f.Cedula, f.Pasaporte, f.EsCedula, $"{f.Nombres} {f.Apellidos}"));
            return d.Documento == null || f.PorNacer ? $"p:{f.Numero}" : $"{d.Columna}:{d.Documento}";
        }
        var grupos = todas.Values.GroupBy(LlaveDe).ToDictionary(g => g.Key, g => g.ToList());
        var clientes = new List<(string Llave, List<FichaPersona> Fichas)>();
        foreach (var f in halladas)
        {
            var llave = LlaveDe(f);
            var fichas = grupos[llave];
            if (fichas.Count > RecorridoContratosService.MaxFichasPorCedula) { llave = $"p:{f.Numero}"; fichas = new List<FichaPersona> { f }; }
            if (clientes.All(c => c.Llave != llave)) clientes.Add((llave, fichas));
        }

        // 3) Los contratos de todas esas fichas, en una sola consulta.
        var numeros = clientes.SelectMany(c => c.Fichas.Select(f => f.Numero)).Distinct().ToList();
        var (contratos, contratados) = await ContratosAsync(cn, numeros, ct);

        // 4) Cada persona con su recorrido; se abre con la ficha que tiene un contrato activo.
        var salida = new List<ClienteHallado>();
        foreach (var (llave, fichas) in clientes)
        {
            var propios = contratos.Where(c => fichas.Any(f => f.Numero == c.Ficha)).ToList();
            var hallada = fichas.FirstOrDefault(f => personas.Contains(f.Numero)) ?? fichas[0];
            var previo = RecorridoContratosService.Armar(propios, hallada.Numero, DateTime.Today, null);
            var principal = previo.Filas.Where(x => x.Clase == "salud" && x.Abierto).Select(x => x.C.Ficha).FirstOrDefault(x => x > 0);
            if (principal == 0) principal = hallada.Numero;
            var cara = fichas.First(f => f.Numero == principal);
            var doc = RecorridoContratosService.DocumentoParaBuscar(new DocumentoPersona(cara.Cedula, cara.Pasaporte, cara.EsCedula, $"{cara.Nombres} {cara.Apellidos}"));
            var recorrido = principal == hallada.Numero ? previo : RecorridoContratosService.Armar(propios, principal, DateTime.Today, null);
            recorrido.FichasDeLaCedula = fichas.Count;
            // Los que están a su nombre sin ser beneficiario: aparte, para no meterlos en su recorrido como paciente.
            var suyos = contratados.Where(c => fichas.Any(f => f.Numero == c.Ficha)).ToList();
            var contrata = suyos.Count > 0 ? RecorridoContratosService.Armar(suyos, principal, DateTime.Today, null) : new RecorridoContratos();
            salida.Add(new ClienteHallado
            {
                Persona = principal, Fichas = fichas.Select(f => f.Numero).ToList(), Nombre = cara.Nombre,
                // Sin documento va en null (hay fichas con la cédula y el pasaporte en blanco): la pantalla dice «sin documento».
                Documento = new[] { doc.Documento, cara.Cedula, cara.Pasaporte }.Select(x => x?.Trim()).FirstOrDefault(x => !string.IsNullOrEmpty(x)),
                TipoDocumento = doc.PorQue == "cedula" ? "C.I." : doc.Columna == 'P' ? "Pasaporte" : "Documento",
                Nacimiento = cara.Nacimiento, Recorrido = recorrido, Contrata = contrata,
                Coinciden = recorrido.Filas.Concat(contrata.Filas).Select(x => Clave(x.C)).Where(coinciden.Contains).ToHashSet()
            });
        }

        // 5) Los beneficiarios de cada contrato (todos los contratos de todas las personas, en una sola consulta).
        var llaves = salida.SelectMany(c => c.Recorrido.Filas.Concat(c.Contrata.Filas).Select(x => x.C)).GroupBy(Clave).Select(g => g.First()).Take(120).ToList();
        var (benef, totales) = await BeneficiariosAsync(cn, llaves, ct);
        foreach (var c in salida)
            foreach (var k in c.Recorrido.Filas.Concat(c.Contrata.Filas).Select(x => Clave(x.C)).Distinct())
            {
                if (benef.TryGetValue(k, out var l)) c.Beneficiarios[k] = l;
                if (totales.TryGetValue(k, out var t)) c.TotalBeneficiarios[k] = t;
            }
        return salida;
    }

    // Lo que se lee de cada contrato, igual para los dos casos de abajo (c = Cl04Contratos).
    private const string ColumnasContrato = @"c.Region, c.CodigoProducto, c.ContratoNumero, c.CodigoPlan, c.VersionPlan, pl.NombrePlan, pl.NombreComercial,
       pl.DiasCarenciaAmbulatorio, pl.DiasCarenciaHospitalario,
       c.CodigoEstadoContrato, es.NombreEstadoContrato, c.FechaInicioContrato, c.FechaFinContrato, c.CodigoMotivoAnulacion, mo.NombreMotivo,
       c.EmpresaNumero, em.RazonSocial, c.ContratoAnterior, c.ArrastraHistoria, c.PersonaNumero AS Titular,
       LTRIM(RTRIM(ISNULL(ti.PersonaNombres, '')) + ' ' + RTRIM(ISNULL(ti.PersonaApellidos, ''))) AS TitularNombre, pr.NombreProducto";
    private const string CatalogosContrato = @"
OUTER APPLY (SELECT TOP 1 p.NombrePlan, p.NombreComercial, p.DiasCarenciaAmbulatorio, p.DiasCarenciaHospitalario FROM Salud.dbo.Pr02Planes p WITH (NOLOCK)
             WHERE p.CodigoProducto = c.CodigoProducto AND p.CodigoPlan = c.CodigoPlan AND p.VersionPlan = c.VersionPlan
             ORDER BY CASE WHEN p.Region = c.Region THEN 0 ELSE 1 END) pl
OUTER APPLY (SELECT TOP 1 x.NombreEstadoContrato FROM Salud.dbo.Cl13EstadoContrato x WITH (NOLOCK) WHERE x.CodigoEstadoContrato = c.CodigoEstadoContrato) es
OUTER APPLY (SELECT TOP 1 x.NombreMotivoAnulacion AS NombreMotivo FROM Salud.dbo.Cl10CatalogoMotivosAnulacion x WITH (NOLOCK) WHERE x.CodigoMotivoAnulacion = c.CodigoMotivoAnulacion) mo
OUTER APPLY (SELECT TOP 1 x.RazonSocial FROM Salud.dbo.Cl01Empresas x WITH (NOLOCK) WHERE x.EmpresaNumero = c.EmpresaNumero) em
LEFT JOIN Salud.dbo.Cl03Personas ti WITH (NOLOCK) ON ti.PersonaNumero = c.PersonaNumero
OUTER APPLY (SELECT TOP 1 x.NombreProducto FROM Salud.dbo.Pr01Productos x WITH (NOLOCK) WHERE x.CodigoProducto = c.CodigoProducto) pr";

    /// <summary>
    /// Los contratos de esas fichas, de las dos formas en que una persona está ligada a un contrato:
    ///   · como BENEFICIARIA (Cl05Beneficiarios): titular o dependiente; el contrato la cubre;
    ///   · como CONTRATANTE (Cl04Contratos.PersonaNumero) sin ser beneficiaria: el contrato está a su nombre y lo paga, pero
    ///     cubre a otros (el plan de un hijo, de sus padres). Medido el 1-dic-2026: 7.359 de los 77.740 contratos activos
    ///     iniciados desde junio (9,5 %). Con solo Cl05, quien llama por esos contratos salía «sin contratos».
    /// </summary>
    private static async Task<(List<ContratoDePersona> Beneficiario, List<ContratoDePersona> Contratante)> ContratosAsync(
        SqlConnection cn, List<int> fichas, CancellationToken ct)
    {
        var beneficiario = new List<ContratoDePersona>();
        var contratante = new List<ContratoDePersona>();
        if (fichas.Count == 0) return (beneficiario, contratante);
        await using var cmd = cn.CreateCommand();
        cmd.CommandTimeout = 40;
        var @in = Lista(cmd, "f", fichas);
        cmd.CommandText = $@"
SELECT {ColumnasContrato},
       b.CodigoRelacion, re.NombreRelacion, b.EstadoBeneficiario, b.FechaInclusion, b.FechaExclusion, b.PersonaNumero AS Ficha
FROM Salud.dbo.Cl05Beneficiarios b WITH (NOLOCK)
JOIN Salud.dbo.Cl04Contratos c WITH (NOLOCK) ON c.Region = b.Region AND c.CodigoProducto = b.CodigoProducto AND c.ContratoNumero = b.ContratoNumero
{CatalogosContrato}
OUTER APPLY (SELECT TOP 1 x.NombreRelacion FROM Salud.dbo.Cl12RelacionDependientes x WITH (NOLOCK) WHERE x.CodigoRelacion = b.CodigoRelacion) re
WHERE b.PersonaNumero IN ({@in});

SELECT TOP (60) {ColumnasContrato},
       CAST(NULL AS int) AS CodigoRelacion, CAST(NULL AS varchar(60)) AS NombreRelacion, 1 AS EstadoBeneficiario,
       ISNULL(c.FechaInicioContrato, c.FechaFinContrato) AS FechaInclusion, CAST(NULL AS datetime) AS FechaExclusion, c.PersonaNumero AS Ficha
FROM Salud.dbo.Cl04Contratos c WITH (NOLOCK)
{CatalogosContrato}
WHERE c.PersonaNumero IN ({@in})
  AND NOT EXISTS (SELECT 1 FROM Salud.dbo.Cl05Beneficiarios b WITH (NOLOCK)
                  WHERE b.Region = c.Region AND b.CodigoProducto = c.CodigoProducto AND b.ContratoNumero = c.ContratoNumero AND b.PersonaNumero = c.PersonaNumero)
ORDER BY c.FechaInicioContrato DESC;";
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        async Task LeerAsync(List<ContratoDePersona> l)
        {
            while (await rd.ReadAsync(ct))
            {
                string? S(string c) => rd[c] is DBNull ? null : Convert.ToString(rd[c])?.Trim();
                int? I(string c) => rd[c] is DBNull ? null : Convert.ToInt32(rd[c]);
                DateTime? D(string c) => rd[c] is DBNull ? null : Convert.ToDateTime(rd[c]);
                l.Add(new ContratoDePersona(
                    RecorridoContratosService.Region(S("Region")), S("CodigoProducto") ?? "", S("NombreProducto"), I("ContratoNumero") ?? 0, S("CodigoPlan"), I("VersionPlan"), S("NombrePlan"),
                    I("CodigoEstadoContrato") ?? 0, S("NombreEstadoContrato"), D("FechaInicioContrato"), D("FechaFinContrato"), I("CodigoMotivoAnulacion"), S("NombreMotivo"),
                    I("EmpresaNumero"), S("RazonSocial"), I("ContratoAnterior"), rd["ArrastraHistoria"] is bool a && a,
                    I("Titular") ?? 0, S("TitularNombre"), I("CodigoRelacion") ?? 0, S("NombreRelacion"), I("EstadoBeneficiario") ?? 0, D("FechaInclusion"), D("FechaExclusion"),
                    S("NombreComercial"), I("DiasCarenciaAmbulatorio"), I("DiasCarenciaHospitalario"), Ficha: I("Ficha") ?? 0));
            }
        }
        await LeerAsync(beneficiario);
        if (await rd.NextResultAsync(ct)) await LeerAsync(contratante);
        // Sin fecha no se puede ubicar en el tiempo (el recorrido la exige).
        contratante.RemoveAll(c => c.Inclusion == null);
        return (beneficiario, contratante);
    }

    private static async Task<(Dictionary<string, List<BeneficiarioHallado>>, Dictionary<string, int>)> BeneficiariosAsync(
        SqlConnection cn, List<ContratoDePersona> contratos, CancellationToken ct)
    {
        var porContrato = new Dictionary<string, List<BeneficiarioHallado>>();
        var totales = new Dictionary<string, int>();
        if (contratos.Count == 0) return (porContrato, totales);
        await using var cmd = cn.CreateCommand();
        cmd.CommandTimeout = 40;
        var valores = new List<string>();
        for (var i = 0; i < contratos.Count; i++)
        {
            valores.Add($"(@r{i}, @p{i}, @n{i})");
            cmd.Parameters.Add(new SqlParameter($"@r{i}", SqlDbType.VarChar, 20) { Value = contratos[i].Region });
            cmd.Parameters.Add(new SqlParameter($"@p{i}", SqlDbType.VarChar, 10) { Value = contratos[i].Producto });
            cmd.Parameters.Add(new SqlParameter($"@n{i}", SqlDbType.Int) { Value = contratos[i].Numero });
        }
        cmd.Parameters.Add(new SqlParameter("@max", SqlDbType.Int) { Value = MaxBeneficiarios });
        cmd.CommandText = $@"
SELECT x.Region, x.CodigoProducto, x.ContratoNumero, x.PersonaNumero, x.CodigoRelacion, re.NombreRelacion, x.Titular, x.EstadoBeneficiario,
       x.FechaInclusion, x.FechaExclusion, x.Total, p.PersonaCedula, p.PersonaPasaporte, p.PersonaNombres, p.PersonaApellidos, p.PersonaFechaNacimiento
FROM (
    SELECT b.Region, b.CodigoProducto, b.ContratoNumero, b.PersonaNumero, b.CodigoRelacion, b.Titular, b.EstadoBeneficiario, b.FechaInclusion, b.FechaExclusion,
           ROW_NUMBER() OVER (PARTITION BY b.Region, b.CodigoProducto, b.ContratoNumero
                              ORDER BY b.Titular DESC, CASE WHEN b.EstadoBeneficiario = 1 THEN 0 ELSE 1 END, b.FechaInclusion, b.PersonaNumero) AS Fila,
           COUNT(*) OVER (PARTITION BY b.Region, b.CodigoProducto, b.ContratoNumero) AS Total
    FROM (VALUES {string.Join(", ", valores)}) k(Region, Producto, Numero)
    JOIN Salud.dbo.Cl05Beneficiarios b WITH (NOLOCK) ON b.Region = k.Region AND b.CodigoProducto = k.Producto AND b.ContratoNumero = k.Numero
) x
LEFT JOIN Salud.dbo.Cl03Personas p WITH (NOLOCK) ON p.PersonaNumero = x.PersonaNumero
OUTER APPLY (SELECT TOP 1 r.NombreRelacion FROM Salud.dbo.Cl12RelacionDependientes r WITH (NOLOCK) WHERE r.CodigoRelacion = x.CodigoRelacion) re
WHERE x.Fila <= @max
ORDER BY x.Region, x.CodigoProducto, x.ContratoNumero, x.Fila;";
        var hoy = DateTime.Today;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            var k = Clave(Convert.ToString(rd["Region"]), Convert.ToString(rd["CodigoProducto"]), Convert.ToInt32(rd["ContratoNumero"]));
            DateTime? D(string c) => rd[c] is DBNull ? null : Convert.ToDateTime(rd[c]);
            var relacion = rd["CodigoRelacion"] is DBNull ? 0 : Convert.ToInt32(rd["CodigoRelacion"]);
            var titular = rd["Titular"] is not DBNull && Convert.ToBoolean(rd["Titular"]);
            var inc = D("FechaInclusion");
            var exc = D("FechaExclusion");
            var estado = rd["EstadoBeneficiario"] is DBNull ? 0 : Convert.ToInt32(rd["EstadoBeneficiario"]);
            var cedula = Texto(rd["PersonaCedula"]);
            if (!porContrato.TryGetValue(k, out var l)) porContrato[k] = l = new List<BeneficiarioHallado>();
            l.Add(new BeneficiarioHallado(
                Convert.ToInt32(rd["PersonaNumero"]),
                RecorridoContratosService.Nombre($"{Texto(rd["PersonaNombres"])} {Texto(rd["PersonaApellidos"])}".Trim()) ?? "Sin nombre",
                string.IsNullOrWhiteSpace(cedula) ? Texto(rd["PersonaPasaporte"]) : cedula,
                titular || relacion == 1 ? "Titular" : RecorridoContratosService.Parentesco(relacion, Texto(rd["NombreRelacion"])),
                titular || relacion == 1,
                estado == 1 && (exc == null || exc.Value.Date >= hoy),
                inc, exc, D("PersonaFechaNacimiento")));
            totales[k] = Convert.ToInt32(rd["Total"]);
        }
        return (porContrato, totales);
    }

    private static async Task<List<int>> EnterosAsync(SqlCommand cmd, CancellationToken ct)
    {
        var l = new List<int>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct)) if (rd[0] is not DBNull) l.Add(Convert.ToInt32(rd[0]));
        return l.Distinct().ToList();
    }
}
