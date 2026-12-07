using System.Security.Cryptography;
using System.Text;
using app_ocr_ai_models.Services.TipoReembolso;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace app_tramites.Controllers.Api;

/// <summary>
/// El despertador de la revisión automática del tipo de reembolso. Una Logic App de Azure (logic-app-nexus-despertador)
/// llama aquí cada pocos minutos con la clave en la cabecera X-Clave-Programador. Nexus decide con AUTO_ACTIVO y
/// AUTO_INTERVALO_MINUTOS si toca una corrida; si toca, la anota y responde enseguida: la bandeja se lee y se clasifica
/// por detrás, en la cola. La Logic App solo dispara: no espera a la corrida.
/// </summary>
[AllowAnonymous]
[ApiController]
[Route("api/TipoReembolso")]
public class TipoReembolsoApiController(ColaTipoReembolso cola, IConfiguration config, ILogger<TipoReembolsoApiController> log) : ControllerBase
{
    public const string Cabecera = "X-Clave-Programador";

    // POST api/TipoReembolso/Despertar
    [HttpPost("Despertar")]
    public async Task<IActionResult> Despertar(CancellationToken ct)
    {
        if (!ClaveValida(config["TipoReembolso:ClaveDespertador"], Request.Headers[Cabecera].ToString()))
        {
            log.LogWarning("[TipoReembolso] Despertar rechazado: la clave no coincide o no está configurada.");
            return Unauthorized();
        }
        var (que, lote) = await cola.DespertarAsync(ct);
        return que switch
        {
            ColaTipoReembolso.Despertar.Anotada => Accepted(new { resultado = "corrida anotada", lote }),
            ColaTipoReembolso.Despertar.Apagado => Ok(new { resultado = "la revisión automática está apagada" }),
            ColaTipoReembolso.Despertar.EnCurso => Ok(new { resultado = "hay una corrida en curso" }),
            _ => Ok(new { resultado = "todavía no toca" }),
        };
    }

    /// <summary>Sin clave configurada no se acepta a nadie. La comparación tarda lo mismo acierte o no.</summary>
    public static bool ClaveValida(string? configurada, string? recibida) =>
        !string.IsNullOrWhiteSpace(configurada) && !string.IsNullOrEmpty(recibida)
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(configurada), Encoding.UTF8.GetBytes(recibida));
}
