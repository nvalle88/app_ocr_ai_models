using Microsoft.AspNetCore.Http;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// La telemetría guarda el cuerpo de cada petición: nunca puede llevar una contraseña.
// =============================================================================
public class TelemetriaSinContrasenasTests
{
    [Theory]
    [InlineData("/Account/Login")]
    [InlineData("/account/login")]
    [InlineData("/Account/Register")]
    [InlineData("/Identity/Account/Login")]
    [InlineData("/Manage/ChangePassword")]
    public void Lo_de_ingreso_y_cuentas_no_se_guarda(string ruta)
    {
        var r = LoggingMiddleware.SinSecretos(new PathString(ruta), "Email=a%40saludsa.com.ec&Password=Secreta123&__RequestVerificationToken=x");
        Assert.DoesNotContain("Secreta123", r);
        Assert.Equal("[omitido: ingreso o cuenta]", r);
    }

    [Fact]
    public void En_un_formulario_se_tapa_la_contrasena_y_queda_lo_demas()
    {
        var r = LoggingMiddleware.SinSecretos(new PathString("/Usuarios/Manage"), "email=b%40saludsa.com.ec&password=Otra456&roles=Administrador");
        Assert.DoesNotContain("Otra456", r);
        Assert.Contains("password=***", r);
        Assert.Contains("roles=Administrador", r);
    }

    [Fact]
    public void En_un_JSON_se_tapa_la_contrasena()
    {
        var r = LoggingMiddleware.SinSecretos(new PathString("/api/x"), "{\"usuario\":\"yvalle\",\"Password\":\"Cl\\\"ave9\",\"otro\":1}");
        Assert.DoesNotContain("ave9", r);
        Assert.Contains("\"Password\":\"***\"", r);
        Assert.Contains("\"usuario\":\"yvalle\"", r);
    }

    [Fact]
    public void En_multipart_se_tapa_la_contrasena()
    {
        var cuerpo = "--b\r\nContent-Disposition: form-data; name=\"NewPassword\"\r\n\r\nTercera789\r\n--b--";
        var r = LoggingMiddleware.SinSecretos(new PathString("/Studio/x"), cuerpo);
        Assert.DoesNotContain("Tercera789", r);
    }

    [Fact]
    public void Lo_que_no_es_contrasena_no_cambia()
    {
        const string cuerpo = "caseCode=00b6d82f&pregunta=hola";
        Assert.Equal(cuerpo, LoggingMiddleware.SinSecretos(new PathString("/Studio/AuditoriaCasos/Preguntar"), cuerpo));
    }
}
