using System.Text.Json;
using System.Text.RegularExpressions;
using app_ocr_ai_models.Areas.Studio.Controllers;
using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services.TipoReembolso;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace app_ocr_ai_models.Tests;

/// <summary>
/// La bitácora: cada paso de un sobre (llegó a Zendesk, datos del sobre, adjuntos, cada documento, cada tipo, la IA con lo
/// que se le mandó y lo que contestó, la decisión y Zendesk) y de la corrida (la bandeja), con su hora de inicio y de fin.
/// </summary>
public class TipoReembolsoBitacoraTests
{
    private static readonly string[] Codigos = { "AMBULATORIO", "HOSPITALARIO", "HOSPITAL_DIA", "HH", "MIXTO", "ONCO" };

    private static ConfiguracionTipoReembolso Cfg()
    {
        var c = new ConfiguracionTipoReembolso
        {
            DxHH = new() { "J34" }, DxParto = new() { "O82" }, DxCancerPrefijos = new() { "C" },
            ProductosOnco = new(StringComparer.OrdinalIgnoreCase) { "ONC" },
            NombreCategoria = new() { ["AMBULATORIO"] = "Ambulatorio", ["HOSPITALARIO"] = "Hospitalario", ["HOSPITAL_DIA"] = "Hospital del día", ["HH"] = "HH", ["MIXTO"] = "Mixto", ["ONCO"] = "Onco" },
            DiasMismoEvento = 7,
        };
        foreach (var k in Codigos)
            c.Tipos[k] = new ConfiguracionTipoReembolso.TipoEmbudo(k, c.NombreCategoria[k], false, k != "ONCO", 0.75m, 0.8m, null);
        c.FrasesPorTipo["HOSPITALARIO"] = new() { ("epicrisis", new Regex("epicrisis")) };
        return c;
    }

    private const string CargosEmergencia =
        "EMERGENCIA\nFECHA DE INGRESO 3/12/2026 FECHA DE SALIDA 3/12/2026\nCONDICION AL SALIR: VIVO AUTORIZACION:\n" +
        "03/12/2026 EMERGENCIA\n10001 1 VISITA EN EMERGENCIA PARA EVALUACION Y MANEJO 1\n" +
        "03/12/2026 EMERGENCIA\n10002 1 CUBICULO DE EMERGENCIA\nTOTALES: 85.40\nSUBTOTAL:\nIVA:\nTOTAL:";

    [Fact]
    public void Un_paso_queda_con_su_hora_de_inicio_y_de_fin()
    {
        var b = new Bitacora { NumeroSobre = "NA-1", LoteId = 4, Usuario = "automático" };
        var p = b.Abrir(PasosBitacora.Documento, "factura.pdf");
        Assert.Null(p.Fin);                                   // abierto: si se corta aquí, queda sin hora de fin
        Bitacora.Cerrar(p, "Leído: 1.200 caracteres");
        Assert.NotNull(p.Fin);
        Assert.True(p.Fin >= p.Inicio);
        Assert.Equal(("NA-1", 4, "automático"), (p.NumeroSobre, p.LoteId, p.Usuario));
        Assert.Equal("Leído: 1.200 caracteres", p.Resultado);
    }

    [Fact]
    public void Los_documentos_que_se_leen_a_la_vez_quedan_todos()
    {
        var b = new Bitacora { NumeroSobre = "NA-1" };
        Parallel.For(0, 200, i => Bitacora.Cerrar(b.Abrir(PasosBitacora.Documento, $"d{i}.pdf"), "Leído"));
        Assert.Equal(200, b.Pasos.Count);
        Assert.All(b.Pasos, p => Assert.NotNull(p.Fin));
    }

    [Fact]
    public void La_llegada_a_Zendesk_se_anota_con_la_hora_del_ticket()
    {
        var creado = new DateTime(2026, 12, 7, 14, 2, 11, DateTimeKind.Utc);
        var p = new Bitacora().Anotar(PasosBitacora.Ticket, creado, creado, "Ticket 10212078", "Se creó el ticket en Zendesk");
        Assert.Equal(creado, p.Inicio);
        Assert.Equal(creado, p.Fin);
    }

    [Fact]
    public void Cada_tipo_deja_su_paso_con_su_resultado_y_por_que()
    {
        var c = Cfg();
        var s = new DatosSobreTipo { NumeroSobre = "NA-1", FechaSobre = new DateTime(2026, 12, 5), Valor = 85.40m, Documentos = new() { ("cargos.pdf", CargosEmergencia) } };
        var motor = MotorTipoReembolso.Evaluar(s, c);
        var b = new Bitacora { NumeroSobre = "NA-1" };
        var ini = new DateTime(2026, 12, 7, 15, 4, 30, DateTimeKind.Utc);
        TipoReembolsoService.AnotarTipos(b, motor, c, ini, ini.AddMilliseconds(3));

        Assert.Equal(6, b.Pasos.Count);
        Assert.All(b.Pasos, p => Assert.Equal((PasosBitacora.Tipo, ini, ini.AddMilliseconds(3)), (p.Paso, p.Inicio, p.Fin!.Value)));
        var amb = Assert.Single(b.Pasos, p => p.Detalle == "Ambulatorio");
        Assert.StartsWith("Confirmado: ", amb.Resultado);
        Assert.StartsWith("Descartado", Assert.Single(b.Pasos, p => p.Detalle == "Hospitalario").Resultado);
    }

    [Fact]
    public void La_IA_guarda_lo_que_se_le_mando_y_lo_que_contesto()
    {
        var c = Cfg();
        var p = new Bitacora().Abrir(PasosBitacora.Ia);
        var ev = new EvidenciaIa { Categoria = "HOSPITAL_DIA", Confianza = 0.62m, Decidio = false, Razon = "ingreso y alta el mismo día" };
        TipoReembolsoService.AnotarIa(p, new TipoReembolsoService.LlamadaIa(ev, "claude-sonnet", 12400, 180, "INSTRUCCIONES", "DOCUMENTOS",
                                                                          "{\"tipo\":\"HOSPITAL_DIA\"}", 3), c);
        Assert.Equal("claude-sonnet, prompt v3, 12.400 tokens de entrada y 180 de salida", p.Detalle);
        Assert.Contains("INSTRUCCIONES", p.Enviado);
        Assert.Contains("DOCUMENTOS", p.Enviado);
        Assert.Equal("{\"tipo\":\"HOSPITAL_DIA\"}", p.Respuesta);
        Assert.Equal("Dice Hospital del día con 62 %: no alcanza para decidir", p.Resultado);
        Assert.NotNull(p.Fin);
    }

    [Fact]
    public void Si_la_IA_falla_queda_por_que()
    {
        var p = new Bitacora().Abrir(PasosBitacora.Ia);
        TipoReembolsoService.AnotarIa(p, new TipoReembolsoService.LlamadaIa(new EvidenciaIa { Error = "timeout" }, null, 0, 0, "S", "M", null, null), Cfg());
        Assert.Equal("No respondió: timeout", p.Resultado);
        Assert.Null(p.Respuesta);
    }

    [Fact]
    public void La_pantalla_separa_cada_vuelta_y_muestra_una_vez_la_llegada_a_Zendesk()
    {
        var t0 = new DateTime(2026, 12, 7, 15, 0, 0, DateTimeKind.Utc);
        PasoVM P(long id, string paso, DateTime ini, int? lote = 4) => new(id, paso, null, null, ini, ini.AddSeconds(1), lote, "automático", null, false);
        var pasos = new[]
        {
            P(1, PasosBitacora.Ticket, t0.AddHours(-3)), P(2, PasosBitacora.Sobre, t0), P(3, PasosBitacora.Documento, t0.AddSeconds(1)),
            P(4, PasosBitacora.Decision, t0.AddSeconds(8)),
            P(5, PasosBitacora.Ticket, t0.AddHours(-3)), P(6, PasosBitacora.Sobre, t0.AddHours(2), null), P(7, PasosBitacora.Decision, t0.AddHours(2).AddSeconds(5), null),
        };
        var (llego, vueltas) = BitacoraVista.Agrupar(pasos);
        Assert.Equal(1, llego!.Id);
        Assert.Equal(2, vueltas.Count);
        Assert.Equal(new long[] { 2, 3, 4 }, vueltas[0].Pasos.Select(p => p.Id));
        Assert.Equal(4, vueltas[0].LoteId);
        Assert.Equal(t0.AddSeconds(9), vueltas[0].Fin);
        Assert.Null(vueltas[1].LoteId);
    }

    [Theory]
    [InlineData(3, "3 ms")]
    [InlineData(8400, "8,4 s")]
    [InlineData(125000, "2 min 5 s")]
    [InlineData(5400000, "1,5 h")]
    public void La_duracion_se_lee_facil(int ms, string esperado)
    {
        var t = new DateTime(2026, 12, 7, 15, 0, 0, DateTimeKind.Utc);
        Assert.Equal(esperado, BitacoraVista.Duracion(t, t.AddMilliseconds(ms)));
    }

    [Fact]
    public void Un_paso_sin_fin_dice_que_no_termino() =>
        Assert.Equal("no terminó", BitacoraVista.Duracion(DateTime.UtcNow, null));

    [Fact]
    public void La_lectura_de_la_bandeja_dice_cuantos_tickets_trajo()
    {
        Assert.Equal("3.916 tickets", ColaTipoReembolso.ResultadoBandeja(3916, 0));
        Assert.Equal("0 tickets", ColaTipoReembolso.ResultadoBandeja(0, 0));
        Assert.Equal("1 ticket", ColaTipoReembolso.ResultadoBandeja(1, 0));
        Assert.Equal("200 tickets (1 llegó repetido y se tomó una vez)", ColaTipoReembolso.ResultadoBandeja(200, 1));
    }

    [Fact]
    public void La_hora_de_creacion_del_ticket_se_lee_en_UTC()
    {
        using var doc = JsonDocument.Parse("{\"created_at\":\"2026-12-07T14:02:11Z\",\"vacio\":null}");
        var f = BandejaZendesk.FechaUtc(doc.RootElement, "created_at");
        Assert.Equal(new DateTime(2026, 12, 7, 14, 2, 11, DateTimeKind.Utc), f);
        Assert.Equal(DateTimeKind.Utc, f!.Value.Kind);
        Assert.Null(BandejaZendesk.FechaUtc(doc.RootElement, "vacio"));
        Assert.Null(BandejaZendesk.FechaUtc(doc.RootElement, "no_esta"));
    }

    [Fact]
    public async Task Los_pasos_se_guardan_con_la_evaluacion_que_dejaron()
    {
        var nombre = Guid.NewGuid().ToString();
        var sp = new ServiceCollection().AddDbContext<ApplicationDbContext>(o => o.UseInMemoryDatabase(nombre)).BuildServiceProvider();
        var b = new Bitacora { NumeroSobre = "NA-1", LoteId = 4 };
        Bitacora.Cerrar(b.Abrir(PasosBitacora.Sobre), "Leído");
        Bitacora.Cerrar(b.Abrir(PasosBitacora.Decision), "Ambulatorio");
        await TipoReembolsoService.GuardarPasosAsync(sp.GetRequiredService<IServiceScopeFactory>(), b.Pasos, NullLogger.Instance, default, 77);

        using var scope = sp.CreateScope();
        var guardados = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Set<TipoReembolsoPaso>().ToListAsync();
        Assert.Equal(2, guardados.Count);
        Assert.All(guardados, p => Assert.Equal((77L, 4), (p.EvaluacionId!.Value, p.LoteId!.Value)));
    }

    [Fact]
    public async Task Si_la_bitacora_no_se_puede_guardar_la_evaluacion_sigue()
    {
        // Sin base (por ejemplo, el script TipoReembolso08 todavía no corrió): no lanza.
        var sp = new ServiceCollection().BuildServiceProvider();
        var b = new Bitacora { NumeroSobre = "NA-1" };
        Bitacora.Cerrar(b.Abrir(PasosBitacora.Sobre), "Leído");
        await TipoReembolsoService.GuardarPasosAsync(sp.GetRequiredService<IServiceScopeFactory>(), b.Pasos, NullLogger.Instance, default);
    }
}
