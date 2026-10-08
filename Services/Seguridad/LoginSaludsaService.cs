using System.Net;
using System.Text.Json;
using app_tramites.Services.Ai.Tools;

namespace app_ocr_ai_models.Services.Seguridad;

/// <summary>
/// Entrar a Nexus con el usuario y la contraseña de red de Salud.
///
/// Se validan contra el servidor de autorización de Salud (ServicioAutorizacion, /oauth2/token),
/// que los comprueba en el directorio activo. Es lo que hace por dentro el LoginGenia de Genia e
/// IMED Cartera, pero sin pasar por api-reembolso-automatico. El ClientId es el de la aplicación
/// «Servicios Saludsa», el mismo de api-reembolso-automatico.
///
/// La contraseña solo pasa: no se guarda ni se escribe en ningún log.
/// Se enciende con Autenticacion:Saludsa:Habilitada = true. Apagado (el valor por defecto)
/// Nexus sigue entrando con sus cuentas propias, como siempre.
/// </summary>
public interface ILoginSaludsaService
{
    bool Habilitado { get; }
    Task<ValidacionSaludsa> ValidarAsync(string usuario, string password, CancellationToken ct);
}

public sealed record UsuarioSaludsa(string Usuario, string NombreCompleto, string? Identificacion);

/// <summary>
/// Lo que respondió el servidor: la persona si las credenciales son buenas; si no, por qué. El
/// motivo es para la bitácora, nunca para la pantalla (diría si la cuenta existe).
/// </summary>
public sealed record ValidacionSaludsa(UsuarioSaludsa? Persona, string? Motivo)
{
    public bool Valida => Persona != null;
}

public sealed class LoginSaludsaService : ILoginSaludsaService
{
    public const string NoDisponible = "No pudimos validar su usuario en este momento. Inténtelo en unos minutos.";

    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<LoginSaludsaService> _log;

    public LoginSaludsaService(IConfiguration config, IHttpClientFactory http, ILogger<LoginSaludsaService> log)
    {
        _config = config; _http = http; _log = log;
    }

    public bool Habilitado => _config.GetValue<bool>("Autenticacion:Saludsa:Habilitada");

    /// <summary>
    /// El usuario de red como lo escribe la persona: «nvalle», «SALUDSA\nvalle» o
    /// «nvalle@saludsa.com.ec» son el mismo.
    /// </summary>
    public static string Normalizar(string usuario)
    {
        var u = (usuario ?? string.Empty).Trim();
        var barra = u.LastIndexOf('\\');
        if (barra >= 0) u = u[(barra + 1)..];
        var arroba = u.IndexOf('@');
        if (arroba >= 0) u = u[..arroba];
        return u.ToLowerInvariant();
    }

    // Recortado: un fin de línea que se cuela en una variable de entorno cambia el ClientId.
    private string? Valor(string llave) => string.IsNullOrWhiteSpace(_config[llave]) ? null : _config[llave]!.Trim();

    public async Task<ValidacionSaludsa> ValidarAsync(string usuario, string password, CancellationToken ct)
    {
        var nombreUsuario = Normalizar(usuario);
        if (nombreUsuario.Length == 0 || string.IsNullOrEmpty(password)) return new(null, "usuario o contraseña vacíos");

        // Llaves propias del ingreso: en local el resto de la app habla con PRUEBAS, pero las
        // personas solo validan contra el servidor de producción.
        var tokenUrl = Valor("Autenticacion:Saludsa:TokenUrl") ?? Valor("Saludsa:Auth:TokenUrl");
        var clientId = Valor("Autenticacion:Saludsa:ClientId") ?? Valor("Saludsa:Auth:ClientId");
        if (tokenUrl == null || clientId == null)
        {
            _log.LogError("[Login Saludsa] Falta el servidor de autorización o el ClientId del ingreso.");
            throw new InvalidOperationException(NoDisponible);
        }

        // A qué servidor se valida (solo el host): en local es fácil quedarse apuntando a pruebas.
        _log.LogInformation("[Login Saludsa] Validando {Usuario} contra {Servidor}.", nombreUsuario,
                            Uri.TryCreate(tokenUrl, UriKind.Absolute, out var destino) ? destino.Host : "(dirección inválida)");

        HttpResponseMessage resp;
        try
        {
            var http = _http.CreateClient("SaludsaLoginAd");
            using var form = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "password"),
                new KeyValuePair<string, string>("username",   nombreUsuario),
                new KeyValuePair<string, string>("password",   password),
                new KeyValuePair<string, string>("client_id",  clientId),
            });
            resp = await http.PostAsync(tokenUrl, form, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "[Login Saludsa] No se pudo contactar el servidor de autorización para {Usuario}.", nombreUsuario);
            throw new InvalidOperationException(NoDisponible, ex);
        }

        using (resp)
        {
            string cuerpo;
            try { cuerpo = await resp.Content.ReadAsStringAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.LogWarning(ex, "[Login Saludsa] Respuesta cortada para {Usuario}.", nombreUsuario);
                throw new InvalidOperationException(NoDisponible, ex);
            }
            var resultado = Interpretar(nombreUsuario, (int)resp.StatusCode, cuerpo);
            if (!resultado.Valida)
                _log.LogInformation("[Login Saludsa] Ingreso rechazado para {Usuario}: {Motivo}.", nombreUsuario, resultado.Motivo);
            return resultado;
        }
    }

    /// <summary>
    /// Lee la respuesta del /oauth2/token. 400 invalid_grant es credenciales malas (o cuenta
    /// bloqueada, deshabilitada o no habilitada en «Servicios Saludsa»); cualquier otra cosa es
    /// que el servicio no está bien, y se dice así para que la persona no reintente su clave.
    /// </summary>
    public static ValidacionSaludsa Interpretar(string usuario, int codigo, string? cuerpo)
    {
        JsonElement raiz;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(cuerpo) ? "null" : cuerpo);
            raiz = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(NoDisponible);
        }
        string? Texto(JsonElement e, string campo) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(campo, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()?.Trim() : null;

        if (codigo is 400 or 401)
        {
            if (Texto(raiz, "error") == "invalid_grant") return new(null, Texto(raiz, "error_description") ?? "credenciales rechazadas");
            throw new InvalidOperationException(NoDisponible);   // invalid_clientId y demás: es configuración
        }
        if (codigo is < 200 or >= 300 || raiz.ValueKind != JsonValueKind.Object) throw new InvalidOperationException(NoDisponible);
        if (string.IsNullOrWhiteSpace(Texto(raiz, "access_token"))) return new(null, "el servidor no entregó token");

        // El token tiene que ser de ESTA persona. El servidor entrega token sin comprobar la
        // clave a unas cuentas técnicas (UsuariosTokenNoValidos) y a esas les pone un usuario
        // fijo en user_data: si el usuario del token no es el que se escribió, no se entra.
        string? enToken = null, nombre = null, identificacion = null;
        var datos = Texto(raiz, "user_data");
        if (!string.IsNullOrWhiteSpace(datos))
        {
            try
            {
                using var d = JsonDocument.Parse(datos);
                enToken = Texto(d.RootElement, "NombreUsuario");
                nombre = Texto(d.RootElement, "NombreCompleto");
                identificacion = Texto(d.RootElement, "Identificacion");
            }
            catch (JsonException) { }
        }
        if (enToken == null || !string.Equals(Normalizar(enToken), usuario, StringComparison.OrdinalIgnoreCase))
            return new(null, "el token no corresponde a este usuario");

        return new(new UsuarioSaludsa(usuario, string.IsNullOrWhiteSpace(nombre) ? usuario : nombre!, identificacion), null);
    }
}

/// <summary>Una persona del directorio activo de Salud.</summary>
public sealed record PersonaDirectorio(string Usuario, string NombreCompleto, string? Correo, string? Identificacion,
                                       string? Cargo, string? Departamento);

/// <summary>
/// Buscar a una persona en el directorio activo de Salud por su usuario de red, para darla de
/// alta en Nexus desde ahí (nombre y correo salen del AD, no se escriben a mano).
/// </summary>
public interface IDirectorioSaludsa
{
    Task<PersonaDirectorio?> BuscarAsync(string usuario, CancellationToken ct);
}

/// <summary>
/// Va por api-armonix «corporativo/ObtenerUsuarioADXNombre», que SOLO lee el directorio.
/// (adminSistema/getUsuarioByNombreUsuario no sirve: si la persona no está en SeguridadSalud,
/// la inserta ahí.)
/// </summary>
public sealed class DirectorioSaludsaService : IDirectorioSaludsa
{
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _http;
    private readonly ISaludsaTokenProvider _token;
    private readonly ILogger<DirectorioSaludsaService> _log;

    public DirectorioSaludsaService(IConfiguration config, IHttpClientFactory http, ISaludsaTokenProvider token,
                                    ILogger<DirectorioSaludsaService> log)
    {
        _config = config; _http = http; _token = token; _log = log;
    }

    public async Task<PersonaDirectorio?> BuscarAsync(string usuario, CancellationToken ct)
    {
        var u = LoginSaludsaService.Normalizar(usuario);
        // Un usuario de red: hasta 20 caracteres (lo que admite Armonix), letras, dígitos,
        // punto, guion o guion bajo (y nada que viaje mal en la ruta).
        if (u.Length is 0 or > 20 || !u.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-')) return null;

        var baseUrl = (_config["Saludsa:BaseUrls:ApiArmonix"] ?? string.Empty).TrimEnd('/');
        if (baseUrl.Length == 0)
            throw new InvalidOperationException("Falta Saludsa:BaseUrls:ApiArmonix para consultar el directorio.");

        string cuerpo;
        try
        {
            var headers = await _token.GetAuthHeadersAsync(ct);
            using var http = _http.CreateClient("SaludsaInternalApi");
            using var msg = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/corporativo/ObtenerUsuarioADXNombre/{Uri.EscapeDataString(u)}");
            foreach (var (nombre, valor) in headers) msg.Headers.TryAddWithoutValidation(nombre, valor);
            using var resp = await http.SendAsync(msg, ct);
            if (!resp.IsSuccessStatusCode)
            {
                _log.LogWarning("[Directorio] ObtenerUsuarioADXNombre respondió {Codigo} para {Usuario}.", (int)resp.StatusCode, u);
                throw new InvalidOperationException("El directorio de Salud no respondió. Inténtelo en unos minutos.");
            }
            cuerpo = await resp.Content.ReadAsStringAsync(ct);
        }
        catch (HttpRequestException ex)
        {
            _log.LogWarning(ex, "[Directorio] Sin conexión con Armonix para {Usuario}.", u);
            throw new InvalidOperationException("El directorio de Salud no respondió. Inténtelo en unos minutos.", ex);
        }

        return LeerPersona(u, cuerpo);
    }

    /// <summary>
    /// No encontrado = "null". Un error interno de Armonix llega como un texto entre comillas: se
    /// trata igual, porque desde aquí no se distingue de verdad.
    /// </summary>
    public static PersonaDirectorio? LeerPersona(string usuario, string? cuerpo)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(cuerpo) ? "null" : cuerpo);
            var d = doc.RootElement;
            if (d.ValueKind != JsonValueKind.Object) return null;
            string? Texto(string campo) =>
                d.TryGetProperty(campo, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
                    ? v.GetString()!.Trim() : null;
            var nombreCompleto = Texto("Nombres") ?? Texto("NombreCompleto");
            if (nombreCompleto == null) return null;
            // El usuario interno es el que se buscó: es con el que la persona escribe al entrar.
            return new PersonaDirectorio(usuario, nombreCompleto, Texto("Correo") ?? Texto("Email"),
                                         Texto("Identificacion"), Texto("Cargo"), Texto("Departamento"));
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
