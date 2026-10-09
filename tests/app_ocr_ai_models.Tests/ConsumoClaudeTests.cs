using System.Security.Claims;
using System.Text.Json;
using app_ocr_ai_models.Services.Auditoria;
using app_ocr_ai_models.Services.Calidad;
using app_tramites.Services.Ai;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Lo que Claude procesa y el auditor no ve (medido el 7-oct-2026): generaciones cortadas al cerrar la
// pantalla, el mismo caso lanzado dos veces, y el caso reenviado entero en cada vuelta sin caché.
// =============================================================================
public class ConsumoClaudeTests
{
    private sealed class Vida : IHostApplicationLifetime
    {
        public readonly CancellationTokenSource Parar = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => Parar.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => Parar.Cancel();
    }

    private static (GeneracionesDictamen, Vida) Registro()
    {
        var vida = new Vida();
        var sp = new ServiceCollection().BuildServiceProvider();
        return (new GeneracionesDictamen(sp.GetRequiredService<IServiceScopeFactory>(), vida, NullLogger<GeneracionesDictamen>.Instance), vida);
    }

    private static readonly ClaimsPrincipal Auditor = new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "yvalle") }, "prueba"));

    private static async Task<List<string>> Leer(GeneracionDictamen g)
    {
        var eventos = new List<string>();
        await foreach (var (ev, datos) in g.Seguir().ReadAllAsync()) eventos.Add(ev + ":" + JsonSerializer.Serialize(datos));
        return eventos;
    }

    [Fact]
    public async Task El_mismo_caso_pedido_dos_veces_es_una_sola_generacion()
    {
        var (reg, _) = Registro();
        var caso = Guid.NewGuid();
        var llamadas = 0;
        var soltar = new TaskCompletionSource();
        GeneracionesDictamen.Generador gen = async (sp, u, c, plan, emitir, ct) =>
        {
            Interlocked.Increment(ref llamadas);
            await emitir("paso", new { paso = 1, texto = "Consultando las coberturas del anexo del plan" });
            await soltar.Task;
            return null;
        };
        var (a, nuevaA) = reg.Iniciar(caso, null, Auditor, gen);
        var (b, nuevaB) = reg.Iniciar(caso, null, Auditor, gen);   // doble clic, otra pestaña, o la pantalla reabierta
        Assert.True(nuevaA);
        Assert.False(nuevaB);
        Assert.Same(a, b);
        Assert.Same(a, reg.EnCurso(caso));
        soltar.SetResult();
        Assert.Null(await a.Terminado);
        Assert.Equal(1, llamadas);
        Assert.Null(reg.EnCurso(caso));
        Assert.Same(a, reg.Ultima(caso));   // la pantalla que se reconecta todavía la encuentra

        var (c2, nuevaC) = reg.Iniciar(caso, null, Auditor, gen);   // terminada: regenerar sí arranca otra
        Assert.True(nuevaC);
        Assert.NotSame(a, c2);
        await c2.Terminado;
    }

    [Fact]
    public async Task Dos_auditores_con_casos_distintos_no_se_cruzan()
    {
        var (reg, _) = Registro();
        Guid casoA = Guid.NewGuid(), casoB = Guid.NewGuid();
        var anaPrincipal = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "ana") }, "prueba"));
        var beaPrincipal = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "bea") }, "prueba"));
        var soltar = new TaskCompletionSource();
        var vistos = new System.Collections.Concurrent.ConcurrentBag<(Guid, string?)>();
        GeneracionesDictamen.Generador gen = async (sp, u, c, plan, emitir, ct) =>
        {
            vistos.Add((c, u.Identity?.Name));
            await emitir("paso", new { paso = 1, texto = "avance del caso " + c });
            await soltar.Task;
            return null;
        };
        var (a, nuevaA) = reg.Iniciar(casoA, null, anaPrincipal, gen);
        var (b, nuevaB) = reg.Iniciar(casoB, null, beaPrincipal, gen);
        Assert.True(nuevaA && nuevaB);                 // dos casos: dos generaciones, a la vez
        Assert.NotSame(a, b);
        soltar.SetResult();
        await Task.WhenAll(a.Terminado, b.Terminado);
        Assert.Contains((casoA, "ana"), vistos);       // cada una con SU caso y SU usuario
        Assert.Contains((casoB, "bea"), vistos);
        Assert.Equal(2, vistos.Count);
        var eventosA = await Leer(a);
        Assert.Contains(eventosA, e => e.Contains(casoA.ToString()));
        Assert.DoesNotContain(eventosA, e => e.Contains(casoB.ToString()));   // quien sigue el caso A no ve nada del B
    }

    [Fact]
    public async Task Cerrar_la_pantalla_no_corta_y_quien_llega_tarde_ve_todo_el_avance()
    {
        var (reg, _) = Registro();
        var caso = Guid.NewGuid();
        var soltar = new TaskCompletionSource();
        var (g, _) = reg.Iniciar(caso, null, Auditor, async (sp, u, c, plan, emitir, ct) =>
        {
            await emitir("paso", new { paso = 1, texto = "coberturas" });
            await soltar.Task;
            await emitir("paso", new { paso = 4, texto = "Dictamen recibido; guardando" });
            return null;
        });
        // El primero sigue el avance y cierra la pantalla a mitad.
        var lector = g.Seguir();
        Assert.True(await lector.WaitToReadAsync());
        g.DejarDeSeguir(lector);
        Assert.False(g.Terminada);

        soltar.SetResult();
        await g.Terminado;
        var eventos = await Leer(g);   // llega cuando ya terminó: igual recibe todo, en orden
        Assert.Equal("paso", eventos[0].Split(':')[0]);
        Assert.Contains(eventos, e => e.Contains("coberturas"));
        Assert.Contains(eventos, e => e.Contains("guardando"));
        Assert.StartsWith("done:", eventos[^1]);
    }

    [Fact]
    public async Task El_error_de_la_generacion_le_llega_a_la_pantalla()
    {
        var (reg, _) = Registro();
        var (g, _) = reg.Iniciar(Guid.NewGuid(), null, Auditor, (sp, u, c, plan, emitir, ct) => Task.FromResult<string?>("El servicio de IA de Azure no está respondiendo"));
        Assert.Equal("El servicio de IA de Azure no está respondiendo", await g.Terminado);
        var eventos = await Leer(g);
        Assert.StartsWith("error:", eventos[^1]);
        Assert.Contains("respondiendo", eventos[^1]);
    }

    [Fact]
    public async Task Si_el_servidor_se_detiene_la_generacion_lo_dice()
    {
        var (reg, vida) = Registro();
        var (g, _) = reg.Iniciar(Guid.NewGuid(), null, Auditor, async (sp, u, c, plan, emitir, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        });
        vida.StopApplication();
        Assert.Contains("reinició el servidor", await g.Terminado);
    }

    [Fact]
    public async Task La_generacion_recibe_al_usuario_que_la_pidio_y_un_scope_propio()
    {
        var (reg, _) = Registro();
        string? quien = null; IServiceProvider? servicios = null;
        var (g, _) = reg.Iniciar(Guid.NewGuid(), "PLAN-1", Auditor, (sp, u, c, plan, emitir, ct) =>
        {
            quien = u.Identity?.Name; servicios = sp;
            return Task.FromResult<string?>(plan == "PLAN-1" ? null : "plan perdido");
        });
        Assert.Null(await g.Terminado);
        Assert.Equal("yvalle", quien);
        Assert.NotNull(servicios);
    }

    // ── La caché: el caso y el historial ya no se pagan enteros en cada vuelta ──

    private static string Json(object o) => JsonSerializer.Serialize(o);
    // La marca de caché en el JSON que va a la API (un null no marca nada).
    private const string Marca = "ephemeral";

    [Fact]
    public void El_mensaje_del_caso_va_con_punto_de_cache()
    {
        var con = Json(ClaudeCompletionService.MensajeCacheable("## Documentos del caso (OCR)\n--- factura.pdf ---"));
        Assert.Contains(Marca, con);
        Assert.Contains("Documentos del caso", con);   // el texto es el mismo
        Assert.DoesNotContain(Marca, Json(ClaudeCompletionService.MensajeCacheable("")));   // vacío: cadena, sin bloque
    }

    [Fact]
    public void Solo_el_ultimo_resultado_lleva_el_punto_que_avanza()
    {
        var r = new List<(string, string, bool)> { ("t1", "{\"a\":1}", false), ("t2", "{\"b\":2}", false), ("t3", "{\"error\":\"x\"}", true) };
        var con = ClaudeCompletionService.BloquesDeResultados(r, conPunto: true);
        Assert.Equal(3, con.Count);
        Assert.DoesNotContain(Marca, Json(con[0]));
        Assert.DoesNotContain(Marca, Json(con[1]));
        Assert.Contains(Marca, Json(con[2]));
        Assert.Contains("t3", Json(con[2]));
        // La vuelta siguiente rearma este mensaje sin marca: la API admite cuatro puntos y tres ya son fijos.
        Assert.All(ClaudeCompletionService.BloquesDeResultados(r, conPunto: false), b => Assert.DoesNotContain(Marca, Json(b)));
    }

    [Fact]
    public void El_consumo_parcial_se_puede_apuntar_aunque_no_haya_dictamen()
    {
        var c = new ConsumoParcial();
        Assert.False(c.HayAlgo);
        c.Vueltas = 3; c.PromptTokens = 90_000; c.CacheReadTokens = 35_000; c.CacheCreationTokens = 17_500; c.CompletionTokens = 1_200;
        Assert.True(c.HayAlgo);
        var r = c.ComoResultado();
        Assert.Equal(90_000, r.PromptTokens);
        Assert.Equal(35_000, r.CacheReadTokens);
        Assert.Equal(17_500, r.CacheCreationTokens);
        Assert.Equal(1_200, r.CompletionTokens);
    }

    // ── El tablero de consumo ──

    private static EjecucionConsumo E(Guid caso, string clase, string estado, DateTime inicio, long entrada, long lectura = 0, long escritura = 0, long salida = 0,
                                      int usos = 1, string agente = "AGENTE_AUDITOR_CASOS", int consultas = 10) =>
        new(Random.Shared.NextInt64(), caso, agente, clase, estado, inicio, usos, entrada, lectura, escritura, salida, consultas);

    [Fact]
    public void Precio_de_lista_de_Opus()
    {
        // Un dictamen mediano del 28-sep al 6-oct: 103.072 entrada · 53.883 lectura · 17.420 escritura · 5.436 salida
        var p = new PreciosClaude();
        Assert.Equal(0.7871m, Math.Round(p.Costo(103_072, 53_883, 17_420, 5_436), 4));
    }

    [Fact]
    public void El_tablero_suma_por_caso_cortes_y_regeneraciones()
    {
        var ahora = new DateTime(2026, 10, 7, 18, 0, 0, DateTimeKind.Utc);
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), chat = Guid.NewGuid();
        var ej = new List<EjecucionConsumo>
        {
            E(a, ConsumoClaudeService.ClaseDictamen, "Completed", ahora.AddHours(-5), 200_000),               // US$ 1,00
            E(a, ConsumoClaudeService.ClaseDictamen, "Completed", ahora.AddHours(-5).AddMinutes(3), 200_000), // regenerado a los 3 min
            E(a, ConsumoClaudeService.ClaseCopiloto, "Completed", ahora.AddHours(-4), 40_000),                // US$ 0,20
            E(b, ConsumoClaudeService.ClaseDictamen, "Failed", ahora.AddHours(-3), 60_000),                   // cortado, con lo registrado
            E(b, ConsumoClaudeService.ClaseDictamen, "Failed", ahora.AddHours(-3), 0, usos: 0),               // cortado sin registro
            E(b, ConsumoClaudeService.ClaseDictamen, "Completed", ahora.AddHours(-2), 100_000, lectura: 100_000),
            E(chat, ConsumoClaudeService.ClaseOtro, "Completed", ahora.AddHours(-1), 20_000, agente: "AGENTE_CHAT_CLIENTE"),
        };
        var vm = ConsumoClaudeService.Armar(ej, new PreciosClaude(), 30, ahora);

        Assert.Equal(3.15m, vm.Total);                       // 1 + 1 + 0,2 + 0,3 + 0 + 0,55 + 0,1
        Assert.Equal(2, vm.Casos);                           // el chat del afiliado no es un caso con dictamen
        Assert.Equal(1.525m, vm.CasoMediana);                // caso a: 2,20 · caso b: 0,85
        Assert.Equal(3, vm.Dictamenes);
        Assert.Equal(1.00m, vm.DictamenMediana);
        Assert.Equal(1, vm.Preguntas);
        Assert.Equal(2, vm.Cortadas);
        Assert.Equal(1, vm.CortadasSinRegistro);
        Assert.Equal(0.30m, vm.CortadasUsd);
        Assert.Equal(1, vm.CasosRegenerados);
        Assert.Equal(1, vm.RegeneradosEnSeguida);
        Assert.Equal(13.9m, vm.PorcentajeCache);             // 100.000 leídos de 720.000 de entrada
        Assert.Equal("AGENTE_AUDITOR_CASOS", vm.PorAgente[0].Agente);
        Assert.Equal(a, vm.MasCaros[0].CaseCode);
    }
}

// =============================================================================
// Cambiar de modelo por agente (Agent.ModelId) y probar otro en Calidad.
// =============================================================================
public class ModelosClaudeTests
{
    [Fact]
    public void Sin_modelo_en_el_agente_sigue_Opus()
    {
        Assert.Equal("claude-opus-4-8", ModelosClaude.Resolver(null));
        Assert.Equal("claude-opus-4-8", ModelosClaude.Resolver("  "));
        Assert.Equal("claude-sonnet-4-6-gt", ModelosClaude.Resolver(" claude-sonnet-4-6-gt "));
    }

    [Fact]
    public void Cada_modelo_tiene_su_precio_y_uno_desconocido_se_cobra_como_Opus()
    {
        var cat = ModelosClaude.Desplegados;
        Assert.Equal(3m, ModelosClaude.Precio(cat, "claude-sonnet-4-6-gt").Entrada);
        Assert.Equal(5m, ModelosClaude.Precio(cat, null).Entrada);
        Assert.Equal(5m, ModelosClaude.Precio(cat, "modelo-que-no-existe").Entrada);
        Assert.Equal("Claude Sonnet 4.6", ModelosClaude.Nombre(cat, "claude-sonnet-4-6-gt"));
    }

    [Fact]
    public void La_huella_del_dictamen_cambia_solo_si_el_modelo_no_es_Opus()
    {
        var conf = new app_tramites.Models.ModelAi.OPAIConfiguration { Code = "CLAUDE_FOUNDRY", EndpointUrl = "https://x/anthropic", Name = "c", ApiKey = "", ConfigType = "" };
        var sinModelo = new app_tramites.Models.ModelAi.Agent { Code = "AGENTE_AUDITOR_CASOS", AgentConfig = conf, MaxTokens = 16000, ThinkingMode = "off" };
        var opus = new app_tramites.Models.ModelAi.Agent { Code = "AGENTE_AUDITOR_CASOS", AgentConfig = conf, MaxTokens = 16000, ThinkingMode = "off", ModelId = "claude-opus-4-8" };
        var huellaDeSiempre = "CLAUDE_FOUNDRY|https://x/anthropic|16000||off";
        Assert.Equal(huellaDeSiempre, app_ocr_ai_models.Areas.Studio.Controllers.AuditoriaCasosController.HuellaModelo(sinModelo));
        Assert.Equal(huellaDeSiempre, app_ocr_ai_models.Areas.Studio.Controllers.AuditoriaCasosController.HuellaModelo(opus));
        Assert.Equal(huellaDeSiempre + "|claude-sonnet-4-6-gt",
            app_ocr_ai_models.Areas.Studio.Controllers.AuditoriaCasosController.HuellaModelo(opus, "claude-sonnet-4-6-gt"));
    }

    [Fact]
    public void El_consumo_cobra_cada_llamada_a_su_modelo()
    {
        var ahora = new DateTime(2026, 10, 7, 18, 0, 0, DateTimeKind.Utc);
        var caso = Guid.NewGuid();
        var ej = new List<EjecucionConsumo>
        {
            new(1, caso, "AGENTE_AUDITOR_CASOS", ConsumoClaudeService.ClaseDictamen, "Completed", ahora.AddHours(-2), 1, 200_000, 0, 0, 0, 10, null),
            new(2, caso, "AGENTE_AUDITOR_CASOS", ConsumoClaudeService.ClaseDictamen, "Completed", ahora.AddHours(-1), 1, 200_000, 0, 0, 0, 10, "claude-sonnet-4-6-gt"),
        };
        var vm = ConsumoClaudeService.Armar(ej, m => PreciosClaude.De(ModelosClaude.Precio(ModelosClaude.Desplegados, m)), 30, ahora);
        Assert.Equal(1.60m, vm.Total);                                       // 200.000 × 5 + 200.000 × 3 por millón
        Assert.Equal(2, vm.PorModelo.Count);
        Assert.Equal(("claude-opus-4-8", 1, 1.00m), vm.PorModelo[0]);
        Assert.Equal(("claude-sonnet-4-6-gt", 1, 0.60m), vm.PorModelo[1]);
    }
}
