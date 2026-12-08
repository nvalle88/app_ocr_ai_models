using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services;
using app_ocr_ai_models.Services.Documents;
using app_ocr_ai_models.Services.Zendesk;
using app_tramites.Data;
using app_tramites.Services.Ai;
using app_tramites.Services.Ai.Tools;
using app_tramites.Services.Graph;
using app_tramites.Services.NexusProcess;
using app_tramites.Utils;
using Core;
using Microsoft.ApplicationInsights;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;

namespace app_ocr_ai_models
{
    public class Program
    {
        public static async Task Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            var ocrAiConnection = builder.Configuration.GetConnectionString("OcrAiConnection") ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");

            builder.Services.AddDbContext<OCRDbContext>(options =>
                options.UseSqlServer(ocrAiConnection));

            var connectionString = builder.Configuration.GetConnectionString("DefaultConnection") ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");

            builder.Services.AddDbContext<ApplicationDbContext>(options =>
                options.UseSqlServer(connectionString));
           
            builder.Services.AddDatabaseDeveloperPageExceptionFilter();

            builder.Services.AddDefaultIdentity<IdentityUser>(options => options.SignIn.RequireConfirmedAccount = false)
                .AddRoles<IdentityRole>()
                .AddEntityFrameworkStores<ApplicationDbContext>();

            // Llaves de Data Protection persistidas: sin esto se regeneran en cada
            // arranque y toda cookie de sesión / token antiforgery emitido antes del
            // reinicio queda inválido (el login se rechaza en silencio y la página
            // solo se repinta). Con carpeta fija, la sesión sobrevive al reinicio.
            var keysDir = new DirectoryInfo(Path.Combine(builder.Environment.ContentRootPath, "App_Data", "keys"));
            keysDir.Create();
            builder.Services.AddDataProtection()
                .PersistKeysToFileSystem(keysDir)
                .SetApplicationName("app_ocr_ai_models");


            builder.Services.AddApplicationInsightsTelemetry();

            var ingresoSalud = builder.Configuration.GetValue<bool>("Autenticacion:Saludsa:Habilitada");
            if (ingresoSalud)
                builder.Services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.FromMinutes(1));

            builder.Services.ConfigureApplicationCookie(options =>
            {
                // Con el ingreso de Salud: una jornada, renovada mientras se usa.
                if (ingresoSalud)
                {
                    options.ExpireTimeSpan = TimeSpan.FromHours(8);
                    options.SlidingExpiration = true;
                }
                // Especifica la ruta personalizada de inicio de sesi�n
                options.LoginPath = "/Account/Login";
            });

            builder.Services.Configure<IdentityOptions>(options =>
            {
                // Other settings can go here
                options.ClaimsIdentity.UserIdClaimType = ClaimTypes.NameIdentifier; ;
            });
            builder.Services.AddControllersWithViews(o => o.Filters.Add<app_ocr_ai_models.Services.Seguridad.FiltroPermisos>());
            builder.Services.AddControllers(); // <-- registrar controllers para APIs

            builder.Services.AddTransient<IEmailSender, EmailSender>();
            builder.Services.AddTransient<INexusService, NexusService>();
            builder.Services.AddMemoryCache();
            // REQ-019r: homologa el texto de la factura contra Salud.dbo.Lr05 y valida Lr46
            // La comprobacion de factura repetida NO pasa por el agente: se
            // pregunta directamente, en cuanto el documento se identifica.
            builder.Services.AddScoped<app_ocr_ai_models.Services.IBuscadorFacturaRepetida,
                                       app_ocr_ai_models.Services.BuscadorFacturaRepetida>();
            // ¿Existe la factura? El repositorio de comprobantes, solo lectura (RepositorioComprobantes.cs).
            builder.Services.AddScoped<app_ocr_ai_models.Services.Auditoria.RepositorioComprobantes>();

            // Comprobar la factura contra el SRI. El BLOQUEO por "no existe en el
            // SRI" esta apagado por defecto -Saludsa:BloquearSiNoEstaEnSri- porque
            // hoy la respuesta de pruebas no lo permite: ver VerificadorSri.cs.
            builder.Services.AddScoped<app_ocr_ai_models.Services.IVerificadorSri,
                                       app_ocr_ai_models.Services.VerificadorSri>();

            // Lo que se consulta SI o SI -contrato, preexistencias, convenio- se
            // lanza en paralelo ANTES de la primera llamada al modelo, para no
            // pagar una ida y vuelta por cada una. Medido: 7,3 herramientas por
            // ejecucion = 8 viajes = 115 segundos.
            builder.Services.AddScoped<app_ocr_ai_models.Services.Ai.IPreValidaciones,
                                       app_ocr_ai_models.Services.Ai.PreValidaciones>();

            // El modelo saca los codigos y estructura los documentos; con esos
            // hechos, QUE CUBRE EL PLAN se consulta y se calcula, no se le
            // pregunta a nadie.
            builder.Services.AddScoped<app_ocr_ai_models.Services.IEvaluadorDeCobertura,
                                       app_ocr_ai_models.Services.EvaluadorDeCobertura>();

            builder.Services.AddScoped<app_ocr_ai_models.Services.Ai.IHomologadorProcedimientos,
                                        app_ocr_ai_models.Services.Ai.HomologadorProcedimientos>();
            builder.Services.AddScoped<IOcrIngestService, OcrIngestService>();
            builder.Services.AddScoped<IZendeskClient, ZendeskClient>(); // REQ-019 T3

            // REQ-019 T22: proveedores documentales (IDocumentSourceProvider + Armonix)
            // ZendeskDocumentProvider se registra con nombre explícito; Armonix directamente.
            builder.Services.AddScoped<ZendeskDocumentProvider>();
            builder.Services.AddScoped<ArmonixDocumentProvider>();

            // REQ-046: ingesta de anexos (subir → OCR → Claude estructura → BD)
            builder.Services.AddScoped<app_ocr_ai_models.Services.Anexos.IAnexoIngestService,
                                       app_ocr_ai_models.Services.Anexos.AnexoIngestService>();
            // Los anexos oficiales de Armonix, a la biblioteca (solo inserta; corre en segundo plano).
            builder.Services.AddSingleton<app_ocr_ai_models.Services.Anexos.ImportadorAnexosArmonix>();

            // REQ-046k: ficha del afiliado resuelta de la BASE (contrato→plan→anexo,
            // deducible, preexistencias) antes de auditar, no por el modelo.
            builder.Services.AddScoped<app_ocr_ai_models.Services.Afiliado.FichaAfiliadoService>();

            // REQ-046n: ¿el sobre COMPLETA a uno anterior? (bdd_MessageBroker) + su atención en
            // Zendesk por servicio (ParametroServicioWeb), con notas internas para el auditor.
            builder.Services.AddScoped<app_ocr_ai_models.Services.Sobres.VinculoSobreService>();
            builder.Services.AddScoped<app_ocr_ai_models.Services.Sobres.LiquidacionesReclamoService>();
            builder.Services.AddScoped<app_ocr_ai_models.Services.Sobres.HistorialPacienteService>();
            // Todos los contratos del paciente (titular o dependiente) y lo que lo cubría el día de la atención. Solo lee.
            builder.Services.AddScoped<app_ocr_ai_models.Services.Afiliado.RecorridoContratosService>();
            // Atención al cliente (el módulo del asesor): buscar a la persona con sus contratos y beneficiarios, y su historial de consultas.
            builder.Services.AddScoped<app_ocr_ai_models.Services.Atencion.BuscadorClientesService>();
            builder.Services.AddScoped<app_ocr_ai_models.Services.Atencion.HistorialAtencionService>();
            // El ticket de Zendesk de la llamada (solo lee): abre la ficha desde el ticket y muestra los de la misma persona.
            builder.Services.AddScoped<app_ocr_ai_models.Services.Atencion.LlamadaZendeskService>();
            // Las atenciones (tablas atencion.*): qué ticket atiende cada asesor con cada persona, con su historial.
            builder.Services.AddScoped<app_ocr_ai_models.Services.Atencion.AtencionesService>();
            builder.Services.AddScoped<app_ocr_ai_models.Services.Atencion.AutorizacionesCitasService>();
            builder.Services.AddScoped<app_ocr_ai_models.Services.Atencion.DatosDelClienteService>();
            builder.Services.AddScoped<app_ocr_ai_models.Services.Atencion.FichaPlanService>();
            builder.Services.AddScoped<app_ocr_ai_models.Services.Atencion.ExclusionesService>();
            // Sus pantallas usan las vistas parciales de Auditoría de Casos (las mismas fichas y cajones), sin copiarlas.
            builder.Services.Configure<Microsoft.AspNetCore.Mvc.Razor.RazorViewEngineOptions>(o =>
                o.ViewLocationExpanders.Add(new app_ocr_ai_models.Services.Atencion.VistasDeAuditoria()));
            builder.Services.AddScoped<app_ocr_ai_models.Services.Afiliado.DeclaracionSaludService>();
            // El ticket de visación del contrato en Zendesk, leído para verlo en Nexus (PDF con PdfPig: sin OCR). Solo lee.
            builder.Services.AddScoped<app_ocr_ai_models.Services.Afiliado.VisacionZendeskService>();
            // Los soportes que el paciente envió en sus sobres de los últimos 90 días (broker + M-Files, sin OCR). Solo lee. Con su
            // interruptor: sin registrar, el controlador lo recibe null y no se muestra ni se le dice nada al modelo.
            if (app_ocr_ai_models.Services.Sobres.DocumentosPreviosService.Habilitado(builder.Configuration))
            {
                builder.Services.AddScoped<app_ocr_ai_models.Services.Sobres.DocumentosPreviosService>();
                // Al abrir el cajón, sus soportes se empiezan a leer (para que la primera búsqueda no espere): una por caso.
                builder.Services.AddSingleton<app_ocr_ai_models.Services.Sobres.PreparacionDocumentosPrevios>();
            }
            // Las quejas del cliente en Zendesk (chip «Quejas»), con su interruptor «Quejas:Habilitado». Solo lee.
            if (app_ocr_ai_models.Services.Afiliado.QuejasClienteService.Habilitado(builder.Configuration))
                builder.Services.AddScoped<app_ocr_ai_models.Services.Afiliado.QuejasClienteService>();
            // El crédito de farmacia del paciente frente al sobre (chip «Farmacia»). Encendido salvo CreditoFarmacia:Habilitado=false. Solo lee.
            if (app_ocr_ai_models.Services.Afiliado.CreditoFarmaciaService.Habilitado(builder.Configuration))
                builder.Services.AddScoped<app_ocr_ai_models.Services.Afiliado.CreditoFarmaciaService>();
            builder.Services.AddScoped<app_ocr_ai_models.Services.Sobres.LiquidacionPdfService>();
            builder.Services.AddScoped<app_ocr_ai_models.Services.Documents.CitasDocumentoService>();

            // REQ-019 T6: motor Claude — factory de proveedor IA + orquestador multi-paso
            builder.Services.AddSingleton<AiCompletionServiceFactory>();
            builder.Services.AddScoped<IProcessOrchestrator, ProcessOrchestrator>();

            // REQ-019 T5: capa de tools (function calling directo)
            // B2/T0b: SaludsaTokenProvider falla en runtime si no hay credenciales (no en startup)
            // B1/T0a: InternalApiToolExecutor falla en runtime si las baseUrl no están configuradas
            // REQ-020g — Las APIs de Saludsa cierran las conexiones ociosas antes
            // de que el pool de HttpClient se entere, y al reutilizar un socket
            // muerto la llamada revienta con "The response ended prematurely".
            // Se midió en vivo contra el endpoint de token: Python funciona
            // porque urllib abre conexión nueva cada vez; HttpClient no.
            // Con un idle timeout corto el pool descarta la conexión antes de
            // que el servidor la cierre por su cuenta.
            static SocketsHttpHandler PoolSano() => new()
            {
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(20),
                PooledConnectionLifetime    = TimeSpan.FromMinutes(2),
                ConnectTimeout              = TimeSpan.FromSeconds(15)
            };

            builder.Services.AddHttpClient("SaludsaOAuth2", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
            }).ConfigurePrimaryHttpMessageHandler(PoolSano);

            builder.Services.AddHttpClient("SaludsaInternalApi", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(60);
            }).ConfigurePrimaryHttpMessageHandler(PoolSano);
            builder.Services.AddSingleton<ISaludsaTokenProvider, SaludsaTokenProvider>();
            builder.Services.AddSingleton<IToolAuthorizationGuard, ToolAuthorizationGuard>();
            builder.Services.AddScoped<IToolExecutor, InternalApiToolExecutor>();
            // Ingreso con el usuario de red de Salud (apagado salvo Autenticacion:Saludsa:Habilitada):
            // se valida contra el servidor de autorización de Salud, que consulta el directorio
            // activo; las altas se buscan en el directorio. Y quién ve qué caso de Auditoría.
            builder.Services.AddHttpClient("SaludsaLoginAd", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
            }).ConfigurePrimaryHttpMessageHandler(PoolSano);
            // REQ-046y: los sitios del gobierno (SRI, ARCSA, ACESS) para verificar prestadores. El SRI se
            // queda colgado sin un User-Agent de navegador (medido 6-oct-2026: 20 s sin respuesta; con él, 0,7 s).
            builder.Services.AddHttpClient(app_ocr_ai_models.Services.Prestadores.ConsultorGobierno.ClienteHttp, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(25);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Nexus-Saludsa");
                client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/html;q=0.9, */*;q=0.8");
            }).ConfigurePrimaryHttpMessageHandler(PoolSano);
            builder.Services.AddScoped<app_ocr_ai_models.Services.Prestadores.IConsultorGobierno, app_ocr_ai_models.Services.Prestadores.ConsultorGobierno>();
            builder.Services.AddScoped<app_ocr_ai_models.Services.Prestadores.VerificacionPrestadorService>();
            // Comprueba al arrancar que cada herramienta SQL del agente tenga su conexión y que su consulta compile.
            builder.Services.AddSingleton<app_ocr_ai_models.Services.Herramientas.EstadoHerramientas>();
            builder.Services.AddHostedService<app_ocr_ai_models.Services.Herramientas.ComprobadorHerramientas>();
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddSingleton<app_ocr_ai_models.Services.Seguridad.ILoginSaludsaService,
                                          app_ocr_ai_models.Services.Seguridad.LoginSaludsaService>();
            builder.Services.AddSingleton<app_ocr_ai_models.Services.Seguridad.IDirectorioSaludsa,
                                          app_ocr_ai_models.Services.Seguridad.DirectorioSaludsaService>();
            builder.Services.AddSingleton<app_ocr_ai_models.Services.Seguridad.IntentosIngreso>();
            builder.Services.AddSingleton<app_ocr_ai_models.Services.Seguridad.MenuNexus>();
            builder.Services.AddScoped<app_ocr_ai_models.Services.Seguridad.AccesoCasos>();
            builder.Services.AddScoped<app_ocr_ai_models.Services.Seguridad.BitacoraSeguridadService>();
            builder.Services.AddScoped<app_ocr_ai_models.Services.Seguridad.SeguridadNexus>();
            // Revisión humana de los dictámenes, tablero de calidad y casos de control (REQ-046w).
            builder.Services.AddScoped<app_ocr_ai_models.Services.Calidad.CalidadDictamenService>();
            // Clasificador de tipo de reembolso (embudo de 6 categorías; tablas TipoReembolso*).
            builder.Services.AddScoped<app_ocr_ai_models.Services.TipoReembolso.TipoReembolsoService>();
            builder.Services.AddScoped<app_ocr_ai_models.Services.TipoReembolso.BandejaZendesk>();
            // Escritura del tipo en Zendesk (apagada por defecto: ZD_ESCRIBIR), trazada y con reintentos.
            builder.Services.AddScoped<app_ocr_ai_models.Services.TipoReembolso.EnviosZendeskTipo>();
            builder.Services.AddHostedService<app_ocr_ai_models.Services.TipoReembolso.EnvioZendeskTipoWorker>();
            // Corridas sobre la bandeja de Zendesk y su revisión automática cada AUTO_INTERVALO_MINUTOS (apagada hasta AUTO_ACTIVO = 1).
            builder.Services.AddSingleton<app_ocr_ai_models.Services.TipoReembolso.ColaTipoReembolso>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<app_ocr_ai_models.Services.TipoReembolso.ColaTipoReembolso>());
            builder.Services.AddScoped<app_ocr_ai_models.Services.Calidad.TableroCalidadService>();
            builder.Services.AddScoped<app_ocr_ai_models.Services.Calidad.ConsumoClaudeService>();
            // El dictamen se genera en el servidor, desligado de la pantalla: una generación a la vez por caso.
            builder.Services.AddSingleton<app_ocr_ai_models.Services.Auditoria.GeneracionesDictamen>();
            builder.Services.AddSingleton<app_ocr_ai_models.Services.Calidad.ColaCorridasControl>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<app_ocr_ai_models.Services.Calidad.ColaCorridasControl>());
            // El contrato y el anexo de Armonix del afiliado, por página (tool que_dice_mi_contrato y visor del chat).
            builder.Services.AddScoped<app_ocr_ai_models.Services.ContratoArmonix.IContratoArmonixService,
                                       app_ocr_ai_models.Services.ContratoArmonix.ContratoArmonixService>();

            // REQ-020: el portal del afiliado resuelve sus contratos por código,
            // no preguntándole al modelo. Va sobre el mismo IToolExecutor para
            // heredar el token, el guardián D2 y la auditoría de ToolInvocation.
            builder.Services.AddScoped<app_ocr_ai_models.Services.Ai.PortalClienteService>();

            // El paso propio del portal: los datos del caso se consultan por código y en
            // paralelo (PreparadorPortal, en segundo plano) y el modelo resuelve sin tools.
            builder.Services.AddSingleton<app_ocr_ai_models.Services.Portal.ProgresoPortal>();
            builder.Services.AddSingleton<app_ocr_ai_models.Services.Portal.ConsultasDirectasPortal>();
            builder.Services.AddSingleton<app_ocr_ai_models.Services.Portal.PreparadorPortal>();
            builder.Services.AddScoped<app_ocr_ai_models.Services.Portal.ResolucionPortalService>();

            // REQ-019 T19/T20/T21: grafo de conocimiento Neo4j (bloqueo B6)
            // Neo4jGraphService falla en runtime si Neo4j:Uri/User/Password no están configurados;
            // no falla en startup. IAsyncDisposable se gestiona por el contenedor DI.
            builder.Services.AddSingleton<IGraphService, Neo4jGraphService>();

            // REQ-038: las credenciales de Zendesk se leen de la tabla de
            // parametros, no de appsettings: ahi se pueden rotar sin desplegar.
            builder.Services.AddSingleton<app_tramites.Services.Zendesk.ParametrosZendesk>();
            builder.Services.AddScoped<IGraphExtractionService, GraphExtractionService>();
            builder.Services.AddScoped<GraphToolExecutor>();

            // opcional: CORS para permitir llamadas desde Postman/otros clientes
            // REQ-019: CORS AllowAnyOrigin es deuda preexistente — restringir a orígenes conocidos (fuera de alcance)
            builder.Services.AddCors(options =>
            {
                options.AddDefaultPolicy(policy => policy
                    .AllowAnyOrigin()
                    .AllowAnyMethod()
                    .AllowAnyHeader());
            });

            builder.Services.AddHttpClient("FileDownloaderClient", client =>
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd("app_tramites-file-downloader/1.0");
                client.Timeout = TimeSpan.FromMinutes(2);
            });
            builder.Services.AddSingleton<FileDownloader>();

            var app = builder.Build();
            // Columnas que agrega un script aparte (Req046z): si la base aún no las tiene, EF las ignora.
            app_ocr_ai_models.Data.EsquemaOpcional.Comprobar(app.Configuration,
                app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("EsquemaOpcional"));

            if (ingresoSalud)
            {
                using var scope = app.Services.CreateScope();
                var logSemilla = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Seguridad");
                try { await app_ocr_ai_models.Services.Seguridad.SeguridadNexus.SembrarAsync(scope.ServiceProvider, logSemilla); }
                catch (Exception ex) { logSemilla.LogError(ex, "[Seguridad] No se pudieron preparar los roles."); }
            }

            var telemetryClient = app.Services.GetRequiredService<TelemetryClient>();
            LoggerService.Configure(telemetryClient);

            // Las páginas que trae el paquete de Identity (registro, ingreso, recuperar clave) no
            // se usan: el ingreso es /Account/Login y las cuentas las da el Administrador.
            app.Use(async (ctx, next) =>
            {
                if (ctx.Request.Path.StartsWithSegments("/Identity"))
                {
                    ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                await next();
            });

            app.UseMiddleware<LoggingMiddleware>();
            app.UseMiddleware<IdTransaccionMiddleware>();

            // Configure the HTTP request pipeline.
            if (app.Environment.IsDevelopment())
            {
                app.UseMigrationsEndPoint();
            }
            else
            {
                app.UseExceptionHandler("/Home/Error");
                // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
                app.UseHsts();
            }

            app.UseHttpsRedirection();
            app.UseStaticFiles();

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();

            app.UseCors(options =>
            {
                options.AllowAnyOrigin();
                options.AllowAnyMethod();
                options.AllowAnyHeader();

            });

            // REQ-019 T4: routing de áreas (aditivo; agrega Studio sin tocar el default)
            app.MapControllerRoute(
                name: "areas",
                pattern: "{area:exists}/{controller=Sobres}/{action=Index}/{id?}");
            app.MapControllerRoute(
                name: "default",
                pattern: "{controller=Home}/{action=Index}/{id?}");
            app.MapRazorPages();
            app.MapControllers(); // <-- mapear rutas de API/Controllers

            // =======================================================
            // === BLOQUE DE INICIALIZACI�N DE DATOS (SEEDING) =======
            // =======================================================

            // Utilizamos un bloque try-catch para manejar errores durante la inicializaci�n
            try
            {
                var scope = app.Services.CreateScope();
                var services = scope.ServiceProvider;

                // Ejecutar la inicializaci�n de roles y usuarios de forma as�ncrona
                //await DataSeeder.SeedRolesAsync(services);
                //await DataSeeder.SeedAdminUserAsync(services);

                // Opcional: Registrar que el Seeding fue exitoso
                LoggerService.LogInformation("Seeding de datos y roles completado con �xito.");
            }
            catch (Exception ex)
            {
                // Capturar y registrar cualquier error de inicializaci�n
                LoggerService.LogErrorMensaje("Ocurri� un error durante el Seeding de datos.");
            }

            // =======================================================
            // === FIN DEL BLOQUE DE INICIALIZACI�N ==================
            // =======================================================


            app.Run();
        }
    }
}
