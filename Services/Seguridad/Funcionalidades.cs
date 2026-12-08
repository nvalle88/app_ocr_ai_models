using System.Security.Claims;

namespace app_ocr_ai_models.Services.Seguridad;

/// <summary>Una cosa que un rol puede hacer en Nexus.</summary>
public sealed record Funcionalidad(string Codigo, string Nombre, string Descripcion);

/// <summary>
/// El catálogo de funcionalidades de Nexus y qué pantalla pide cada una.
///
/// Como en Genia, un rol es un conjunto de funcionalidades y el menú enseña solo lo que el rol
/// permite. A diferencia de Genia, el catálogo vive aquí y no en una tabla: cada funcionalidad
/// existe porque hay código que la protege, así que no tiene sentido crearla desde una pantalla.
/// Lo que un rol tiene se guarda en AspNetRoleClaims (tipo <see cref="TipoClaim"/>).
/// </summary>
public static class Funcionalidades
{
    public const string TipoClaim = "nexus:funcionalidad";

    public const string AuditoriaCasos   = "AUDITORIA_CASOS";
    public const string AuditoriaTodos   = "AUDITORIA_TODOS";
    public const string UsarIa           = "USAR_IA";
    public const string BibliotecaVer    = "BIBLIOTECA_VER";
    public const string BibliotecaAdmin  = "BIBLIOTECA_ADMIN";
    public const string Sobres           = "SOBRES";
    public const string PortalAfiliado   = "PORTAL_AFILIADO";
    public const string ConsultaAfiliado = "CONSULTA_AFILIADO";
    public const string CasosHistorico   = "CASOS_HISTORICO";
    public const string Configuracion    = "CONFIGURACION";
    public const string Seguridad        = "SEGURIDAD";
    public const string Calidad          = "CALIDAD";
    // Tipo de reembolso: permisos propios, aparte de Auditoría de Casos (quien clasifica no es quien audita), uno por
    // tarea. Los roles del módulo los combinan (RolesIniciales); el Administrador técnico pasa siempre, pero la operación
    // —corridas, reglas, prompt, escritura en Zendesk— es de los roles del proceso.
    public const string TipoReembolsoVer      = "TIPO_REEMBOLSO_VER";
    public const string TipoReembolsoRevisar  = "TIPO_REEMBOLSO_REVISAR";
    public const string TipoReembolsoReglas   = "TIPO_REEMBOLSO_REGLAS";
    public const string TipoReembolsoIa       = "TIPO_REEMBOLSO_IA";
    public const string TipoReembolsoCorridas = "TIPO_REEMBOLSO_CORRIDAS";
    public const string TipoReembolsoZendesk  = "TIPO_REEMBOLSO_ZENDESK";
    /// <summary>Cualquiera de los permisos del módulo: basta uno para entrar a la bandeja y ver los tipos.</summary>
    public static readonly string[] TipoReembolsoTodos =
        { TipoReembolsoVer, TipoReembolsoRevisar, TipoReembolsoReglas, TipoReembolsoIa, TipoReembolsoCorridas, TipoReembolsoZendesk };

    // Roles del clasificador de tipo de reembolso (se crean solos al arrancar, con sus permisos iniciales).
    public const string RolClasificador        = "Clasificador de reembolsos";
    public const string RolSupervisorTipo      = "Supervisor de clasificación";
    public const string RolAnalistaTipo        = "Analista del clasificador";
    public const string RolResponsableZendesk  = "Responsable de Zendesk";
    public const string RolConsultaTipo        = "Consulta de clasificación";
    public const string AtencionCliente  = "ATENCION_CLIENTE";

    /// <summary>El rol del asesor que atiende llamadas: se crea solo, con «Atención al cliente».</summary>
    public const string RolAsesor = "Asesor";

    public static readonly IReadOnlyList<Funcionalidad> Catalogo = new[]
    {
        new Funcionalidad(AuditoriaCasos,   "Auditoría de Casos",            "Buscar sobres, cargarlos y auditar SUS casos (los que cargó o le asignaron)."),
        new Funcionalidad(AuditoriaTodos,   "Ver y reasignar todos los casos", "Ver los casos de Auditoría de todos los auditores y pasarlos de uno a otro."),
        new Funcionalidad(UsarIa,           "Usar la IA en los casos",       "Generar el dictamen, preguntarle al caso, redactar la carta al cliente y buscar con IA en los sobres anteriores. Sin ella el caso se carga y se consulta igual (Document Intelligence lee los documentos), sin llamar a la IA."),
        new Funcionalidad(BibliotecaVer,    "Biblioteca de anexos: ver",     "Consultar los anexos y contratos estructurados."),
        new Funcionalidad(BibliotecaAdmin,  "Biblioteca de anexos: cargar",  "Cargar, importar desde Armonix y eliminar anexos y contratos."),
        new Funcionalidad(Sobres,           "Bandeja de sobres",             "La bandeja de sobres y su análisis paso a paso."),
        new Funcionalidad(PortalAfiliado,   "Portal del afiliado",           "El portal donde el afiliado presenta su reembolso."),
        new Funcionalidad(ConsultaAfiliado, "Consulta del afiliado",         "El chat de consulta del afiliado."),
        new Funcionalidad(CasosHistorico,   "Casos (histórico)",             "La lista clásica de casos de Nexus, con sus notas y documentos."),
        new Funcionalidad(Configuracion,    "Configuración",                 "Agentes, prompts, tools, procesos, OCR y almacenamiento."),
        new Funcionalidad(Seguridad,        "Seguridad",                     "Usuarios, roles y bitácora de seguridad."),
        new Funcionalidad(TipoReembolsoVer,      "Tipo de reembolso: consultar",  "Ver la bandeja, cada sobre con lo que dijo cada regla, los tipos, las reglas con su medición y la bitácora. Sin cambiar nada."),
        new Funcionalidad(TipoReembolsoRevisar,  "Tipo de reembolso: revisar",    "Confirmar o corregir el tipo que dio Nexus. Lo que se corrige sirve para medir las reglas."),
        new Funcionalidad(TipoReembolsoReglas,   "Tipo de reembolso: reglas",     "Mantener los tipos, parámetros, listas (diagnósticos, frases de los documentos), reglas aprendidas como consulta, y recalificar un sobre."),
        new Funcionalidad(TipoReembolsoIa,       "Tipo de reembolso: prompt de la IA", "Probar el prompt de la IA con sobres reales y guardar versiones nuevas."),
        new Funcionalidad(TipoReembolsoCorridas, "Tipo de reembolso: corridas",   "Lanzar y detener corridas sobre la bandeja, fijar sus topes de gasto (lectura de documentos e IA) y la revisión automática."),
        new Funcionalidad(TipoReembolsoZendesk,  "Tipo de reembolso: escritura en Zendesk", "Encender o apagar que Nexus escriba el tipo en los tickets, seguir los envíos y reintentar o cancelar los fallidos."),
        new Funcionalidad(AtencionCliente,  "Atención al cliente",           "Buscar a un cliente por cédula, nombre, contrato o sobre y ver su ficha: contratos, beneficiarios, reembolsos, liquidaciones, crédito de farmacia y quejas. Solo consulta."),
        new Funcionalidad(Calidad,          "Calidad de los dictámenes",     "El tablero de calidad (acuerdo con la IA, motivos, comparación con Armonix) y los casos de control para probar un prompt o un modelo."),
    };

    /// <summary>Lo que traen los roles que se crean solos al encender el ingreso de Salud.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> RolesIniciales = new Dictionary<string, string[]>
    {
        [AccesoCasos.RolSupervisor] = new[] { AuditoriaCasos, AuditoriaTodos, UsarIa, BibliotecaVer, Calidad },
        [AccesoCasos.RolAuditor]    = new[] { AuditoriaCasos, UsarIa, BibliotecaVer },
        // Carga y consulta los casos (M-Files, Document Intelligence, la base, Zendesk) sin llamar a la IA.
        [AccesoCasos.RolConsulta]   = new[] { AuditoriaCasos, BibliotecaVer },
        // Tipo de reembolso, por tarea. Quien clasifica revisa; el supervisor del equipo además corre la bandeja; el
        // analista mantiene reglas y prompt tras medir; quien responde por Zendesk decide cuándo Nexus escribe.
        [RolClasificador]       = new[] { TipoReembolsoVer, TipoReembolsoRevisar },
        [RolSupervisorTipo]     = new[] { TipoReembolsoVer, TipoReembolsoRevisar, TipoReembolsoCorridas },
        [RolAnalistaTipo]       = new[] { TipoReembolsoVer, TipoReembolsoReglas, TipoReembolsoIa, TipoReembolsoCorridas },
        [RolResponsableZendesk] = new[] { TipoReembolsoVer, TipoReembolsoZendesk },
        [RolConsultaTipo]       = new[] { TipoReembolsoVer },
        // El asesor del call center: consulta la ficha del cliente; no audita ni usa la IA.
        [RolAsesor]                 = new[] { AtencionCliente },
    };

    /// <summary>
    /// Qué funcionalidades abren una pantalla (basta una). Vacío = basta haber entrado;
    /// null = solo el Administrador: lo que no está en este mapa queda cerrado por defecto
    /// (la plantilla SmartAdmin arrastra decenas de pantallas de demo).
    /// </summary>
    public static string[]? Requeridas(string? area, string? controlador, string? accion)
    {
        var a = (area ?? string.Empty).ToLowerInvariant();
        var c = (controlador ?? string.Empty).ToLowerInvariant();
        var x = (accion ?? string.Empty).ToLowerInvariant();

        if (a.Length == 0 && c is "home" or "account" or "manage") return Array.Empty<string>();

        if (a == "studio")
            return c switch
            {
                "auditoriacasos" => new[] { AuditoriaCasos },
                "seguridad"      => new[] { Seguridad },
                "calidad"        => new[] { Calidad },
                "tiporeembolso" => x switch
                {
                    "revisar"     => new[] { TipoReembolsoRevisar },
                    "recalificar" => new[] { TipoReembolsoReglas },
                    "corridas" or "lanzar" or "detener" or "automatico" or "lote" or "estado" or "descargar"
                                  => new[] { TipoReembolsoCorridas },
                    _             => TipoReembolsoTodos,
                },
                "tiporeembolsoreglas" => x switch
                {
                    "index" or "bitacora"       => TipoReembolsoTodos,
                    "prompt" or "promptguardar" => new[] { TipoReembolsoIa },
                    // Los topes de gasto de las corridas se guardan aquí también: la acción mira la clave.
                    "parametro"                 => new[] { TipoReembolsoReglas, TipoReembolsoCorridas },
                    _                           => new[] { TipoReembolsoReglas },
                },
                "tiporeembolsoenvios" => new[] { TipoReembolsoZendesk },
                // El caso de Auditoría abre el anexo y el contrato de su plan.
                "anexos" when x is "documento" or "contrato" => new[] { BibliotecaVer, BibliotecaAdmin, AuditoriaCasos },
                "anexos" when x is "index" or "detalle"      => new[] { BibliotecaVer, BibliotecaAdmin },
                "anexos"         => new[] { BibliotecaAdmin },
                "sobres" or "analizar" or "auditoria" or "clasificacion" or "expediente" or "resolucion" or "chat"
                                 => new[] { Sobres },
                "cliente"        => new[] { PortalAfiliado },
                "chatcliente"    => new[] { ConsultaAfiliado },
                "atencioncliente" => new[] { AtencionCliente },
                "diagnostico"    => new[] { Configuracion },
                _                => null,
            };

        return c switch
        {
            // El visor del caso de Auditoría y el del portal bajan los documentos por aquí; de
            // quién es el caso lo revisa la propia acción.
            "nexus" when x == "downloadcasedocument"
                => new[] { AuditoriaCasos, CasosHistorico, PortalAfiliado, ConsultaAfiliado, Sobres },
            "nexus" => new[] { CasosHistorico },
            "mantenedores" or "configuracionai" or "agente" or "prompt" or "proceso" or "asignacionprompt"
                or "accessagentpolicy" or "agentprocess" or "ocrheader" or "ocrplatform" or "ocrsetting"
                or "ocrtest" or "azureblobconf" => new[] { Configuracion },
            "usuarios" => new[] { Seguridad },
            _ => null,
        };
    }
}

/// <summary>Quién puede qué, leído de la sesión (los roles y sus funcionalidades vienen en la cookie).</summary>
public static class PermisosNexus
{
    /// <summary>
    /// La portada (Inicio) es el espacio de trabajo de la Auditoría de Casos: solo la ve quien audita. Los demás entran
    /// directo a su primer módulo, en este orden. Sin ninguno: null (acceso denegado).
    /// </summary>
    public static readonly IReadOnlyList<(string[] Funcionalidades, string Url)> Modulos = new (string[], string)[]
    {
        (Funcionalidades.TipoReembolsoTodos, "/Studio/TipoReembolso"),
        (new[] { Funcionalidades.AtencionCliente }, "/Studio/AtencionCliente"),   // el asesor entra directo a buscar al cliente
        (new[] { Funcionalidades.Calidad }, "/Studio/Calidad"),
        (new[] { Funcionalidades.BibliotecaVer, Funcionalidades.BibliotecaAdmin }, "/Studio/Anexos"),
        (new[] { Funcionalidades.Sobres }, "/Studio/Sobres"),
        (new[] { Funcionalidades.PortalAfiliado }, "/Studio/Cliente"),
        (new[] { Funcionalidades.ConsultaAfiliado }, "/Studio/ChatCliente"),
        (new[] { Funcionalidades.Configuracion }, "/Mantenedores/Config"),
        (new[] { Funcionalidades.Seguridad }, "/Studio/Seguridad/Usuarios"),
    };

    public static bool VeInicio(ClaimsPrincipal? u) => Tiene(u, Funcionalidades.AuditoriaCasos);

    /// <summary>A dónde entra quien no ve la portada.</summary>
    public static string? PrimerModulo(ClaimsPrincipal? u) =>
        Modulos.FirstOrDefault(m => m.Funcionalidades.Any(f => Tiene(u, f))).Url;

    public static bool EsAdministrador(ClaimsPrincipal? u) => u?.IsInRole(AccesoCasos.RolAdministrador) == true;

    public static bool Tiene(ClaimsPrincipal? u, string funcionalidad) =>
        u?.Identity?.IsAuthenticated == true
        && (EsAdministrador(u) || u.HasClaim(Funcionalidades.TipoClaim, funcionalidad));
}

/// <summary>Para las vistas: qué se enseña en el menú. Apagado el ingreso de Salud, todo, como antes.</summary>
public sealed class MenuNexus
{
    private readonly ILoginSaludsaService _login;
    public MenuNexus(ILoginSaludsaService login) => _login = login;

    public bool Encendido => _login.Habilitado;

    public bool Ve(ClaimsPrincipal? u, params string[] funcionalidades) =>
        !_login.Habilitado || funcionalidades.Any(f => PermisosNexus.Tiene(u, f));
}
