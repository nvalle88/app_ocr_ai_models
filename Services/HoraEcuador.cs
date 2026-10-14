namespace app_ocr_ai_models.Services;

/// <summary>
/// La hora que ve el auditor es la de Ecuador (UTC-5, sin horario de verano). En el App Service
/// la hora local del servidor es UTC: <c>ToLocalTime()</c> mostraba las 14:31 como 19:31.
/// </summary>
public static class HoraEcuador
{
    private static readonly TimeZoneInfo Zona = Buscar();

    private static TimeZoneInfo Buscar()
    {
        foreach (var id in new[] { "SA Pacific Standard Time", "America/Guayaquil", "America/Bogota" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.CreateCustomTimeZone("Ecuador", TimeSpan.FromHours(-5), "Ecuador", "Ecuador");
    }

    /// <summary>Un instante con zona (p. ej. las fechas ISO de Zendesk) en hora de Ecuador.</summary>
    public static DateTime De(DateTimeOffset instante) => TimeZoneInfo.ConvertTime(instante, Zona).DateTime;

    /// <summary>Una fecha guardada en UTC (DateTime.UtcNow) en hora de Ecuador.</summary>
    public static DateTime DeUtc(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zona);

    /// <summary>Una hora de Ecuador en UTC, para comparar con lo guardado (p. ej. el inicio de un día del filtro).</summary>
    public static DateTime AUtc(DateTime ecuador) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(ecuador, DateTimeKind.Unspecified), Zona);

    /// <summary>Texto ISO de Zendesk → "dd/MM/yyyy HH:mm" en hora de Ecuador (o el texto tal cual).</summary>
    public static string Texto(string? iso, string formato = "dd/MM/yyyy HH:mm") =>
        DateTimeOffset.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d)
            ? De(d).ToString(formato) : (iso ?? "");
}
