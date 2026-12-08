namespace app_ocr_ai_models.Data;

/// <summary>
/// JSON_VALUE de SQL Server en las consultas de EF (registrado en ApplicationDbContext). Saca un dato de una columna JSON
/// sin traer la columna entera: p. ej. el producto de la evidencia de una evaluación.
/// </summary>
public static class SqlJson
{
    public static string? Valor(string? json, string ruta) => throw new NotSupportedException("SqlJson.Valor solo se usa dentro de una consulta a SQL Server.");
}
