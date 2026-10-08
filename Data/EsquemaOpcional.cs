using Microsoft.Data.SqlClient;

namespace app_ocr_ai_models.Data;

/// <summary>
/// Columnas nuevas que el código usa si la base ya las tiene (las agrega un script que corre el DBA o el dueño de la
/// base, no la app). Al arrancar se mira si existen; si no, EF las ignora y todo funciona como antes. Correr el script
/// y reiniciar la app las enciende. Por defecto se asumen presentes (las pruebas usan bases en memoria).
/// Script: Data/Migrations/SQL/Req046z_PROD_ModeloPorLlamada.sql
/// </summary>
public static class EsquemaOpcional
{
    /// <summary>dbo.Usage.Modelo — con qué modelo se hizo cada llamada (para cobrarla a su precio).</summary>
    public static bool ModeloEnUsage { get; set; } = true;

    /// <summary>dbo.CorridaControl.ModeloCandidato — probar los casos de control con otro modelo.</summary>
    public static bool ModeloEnCorrida { get; set; } = true;

    public static void Comprobar(IConfiguration config, ILogger log)
    {
        ModeloEnUsage   = Existe(config.GetConnectionString("OcrAiConnection"), "dbo.Usage", "Modelo", log);
        ModeloEnCorrida = Existe(config.GetConnectionString("DefaultConnection"), "dbo.CorridaControl", "ModeloCandidato", log);
        log.LogInformation("Esquema opcional: Usage.Modelo {Usage} · CorridaControl.ModeloCandidato {Corrida}.", ModeloEnUsage, ModeloEnCorrida);
    }

    private static bool Existe(string? cadena, string tabla, string columna, ILogger log)
    {
        if (string.IsNullOrWhiteSpace(cadena)) return false;
        try
        {
            var csb = new SqlConnectionStringBuilder(cadena) { ConnectTimeout = 15 };
            using var cn = new SqlConnection(csb.ConnectionString);
            cn.Open();
            using var cmd = new SqlCommand("SELECT COL_LENGTH(@t, @c)", cn) { CommandTimeout = 15 };
            cmd.Parameters.Add(new SqlParameter("@t", System.Data.SqlDbType.VarChar, 128) { Value = tabla });
            cmd.Parameters.Add(new SqlParameter("@c", System.Data.SqlDbType.VarChar, 128) { Value = columna });
            return cmd.ExecuteScalar() is not (null or DBNull);
        }
        catch (Exception ex)
        {
            // Sin conexión al arrancar: se trabaja como antes; al reiniciar se vuelve a mirar.
            log.LogWarning(ex, "No se pudo comprobar si existe {Tabla}.{Columna}: se trabaja sin ella.", tabla, columna);
            return false;
        }
    }
}
