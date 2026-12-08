using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services.TipoReembolso;
using app_tramites.Services.Zendesk;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Anotar una tanda de envíos a Zendesk (lo que pasa al confirmar la vista previa), en una base en memoria: se anota solo
// lo que se vio y se marcó, con lo que tenía el ticket al confirmar; uno por uno reemplaza lo de la cola; con la
// escritura apagada no se anota nada. Nada de esto escribe en Zendesk: eso lo hace después el envío, ticket por ticket.
// =============================================================================
public class TipoReembolsoAnotarEnviosTests
{
    private sealed class SinHttp : IHttpClientFactory { public HttpClient CreateClient(string name) => throw new InvalidOperationException("No debe llamar a Zendesk."); }

    private static (EnviosZendeskTipo Svc, ApplicationDbContext Db) Servicio(bool escribir)
    {
        var o = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase("anotar-" + Guid.NewGuid())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        var db = new ApplicationDbContext(o);
        db.Add(new TipoReembolsoParametro { Clave = "ZD_ESCRIBIR", Valor = escribir ? "1" : "0" });
        db.Add(new TipoReembolsoCategoria { Codigo = "AMBULATORIO", Nombre = "Ambulatorio", ValorZendesk = "ambulatorio", Activa = true, Orden = 1 });
        db.Add(new TipoReembolsoCategoria { Codigo = "HOSPITALARIO", Nombre = "Hospitalario", ValorZendesk = "hospitalario", Activa = true, Orden = 2 });
        db.SaveChanges();
        var zd = new ParametrosZendesk(new ConfigurationBuilder().Build(), NullLogger<ParametrosZendesk>.Instance);
        return (new EnviosZendeskTipo(db, zd, new SinHttp(), new MemoryCache(new MemoryCacheOptions()), NullLogger<EnviosZendeskTipo>.Instance), db);
    }

    private static LineaPlan Linea(string sobre, long ticket, CasoEnvio caso, string? enZendesk = null, EnvioPrevio? abierto = null) => new(new CandidatoEnvio
    {
        NumeroSobre = sobre, Ticket = ticket, Categoria = "HOSPITALARIO", Valor = "hospitalario", Producto = "PLUS",
        ZendeskValor = enZendesk, Abierto = abierto,
    }, caso, "lo que vio la persona");

    [Fact]
    public async Task Con_la_escritura_apagada_no_se_anota_nada()
    {
        var (svc, db) = Servicio(escribir: false);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.AnotarAsync(AccionTanda.Enviar, "Corrida 1", 1, new[] { Linea("NA-1", 1, CasoEnvio.Va) }, new Dictionary<long, string>(), "nvalle", default));
        Assert.Empty(db.Set<TipoReembolsoEnvio>());
        Assert.Empty(db.Set<TipoReembolsoTanda>());
    }

    [Fact]
    public async Task Se_anota_solo_lo_que_se_vio_y_se_marco()
    {
        var (svc, db) = Servicio(escribir: true);
        var plan = new[]
        {
            Linea("NA-1", 1, CasoEnvio.Va),
            Linea("NA-2", 2, CasoEnvio.Sobrescribe, "ambulatorio"),   // marcado, sigue igual
            Linea("NA-3", 3, CasoEnvio.Sobrescribe, "ambulatorio"),   // se le quitó la marca
            Linea("NA-4", 4, CasoEnvio.Sobrescribe, "otro tipo"),     // marcado, pero cambió desde la vista previa
            Linea("NA-5", 5, CasoEnvio.YaTiene, "hospitalario"),
        };
        var marcados = new Dictionary<long, string> { [2] = "Ambulatorio", [4] = "ambulatorio" };
        var (tanda, fuera) = await svc.AnotarAsync(AccionTanda.Enviar, "Corrida 1 · todos", 1, plan, marcados, "nvalle", default);

        Assert.NotNull(tanda);
        Assert.Equal(2, tanda!.Total);
        Assert.Equal(1, tanda.Sobrescriben);
        Assert.Equal(1, tanda.LoteId);
        var envios = db.Set<TipoReembolsoEnvio>().OrderBy(e => e.NumeroSobre).ToList();
        Assert.Equal(new[] { "NA-1", "NA-2" }, envios.Select(e => e.NumeroSobre));
        Assert.All(envios, e =>
        {
            Assert.Equal(EstadoEnvio.Pendiente, e.Estado);
            Assert.Equal(EnviosZendeskTipo.OrigenManual, e.Origen);
            Assert.Equal(tanda.Id, e.Tanda);
            Assert.Equal("PLUS", e.Producto);
            Assert.Equal("hospitalario", e.ValorZendesk);
        });
        Assert.False(envios[0].Sobrescribir);
        Assert.Null(envios[0].ValorVisto);
        Assert.True(envios[1].Sobrescribir);
        Assert.Equal("ambulatorio", envios[1].ValorVisto);   // lo que tenía el ticket al confirmar

        Assert.Equal(3, fuera.Count);
        Assert.Contains(fuera, l => l.C.NumeroSobre == "NA-3" && l.Que.StartsWith("No se marcó"));
        Assert.Contains(fuera, l => l.C.NumeroSobre == "NA-4" && l.Que.StartsWith("Cambió desde que lo viste"));
        Assert.Contains(fuera, l => l.C.NumeroSobre == "NA-5" && l.Caso == CasoEnvio.YaTiene);
        Assert.Equal(2, db.Set<TipoReembolsoEnvioIntento>().Count(i => i.Resultado == "Pedido"));
        Assert.Contains("Ya tienen ese tipo: 1", tanda.Resumen);
    }

    [Fact]
    public async Task Si_no_queda_ninguno_no_se_crea_la_tanda()
    {
        var (svc, db) = Servicio(escribir: true);
        var (tanda, fuera) = await svc.AnotarAsync(AccionTanda.Enviar, "Sobre NA-3", null,
            new[] { Linea("NA-3", 3, CasoEnvio.Sobrescribe, "ambulatorio") }, new Dictionary<long, string>(), "nvalle", default);
        Assert.Null(tanda);
        Assert.Single(fuera);
        Assert.Empty(db.Set<TipoReembolsoTanda>());
    }

    [Fact]
    public async Task Uno_por_uno_reemplaza_el_envio_que_estaba_en_la_cola()
    {
        var (svc, db) = Servicio(escribir: true);
        var viejo = new TipoReembolsoEnvio
        {
            NumeroSobre = "NA-1", Ticket = 1, Categoria = "AMBULATORIO", ValorZendesk = "ambulatorio", Origen = EnviosZendeskTipo.OrigenRevision,
            Usuario = "otra", Estado = EstadoEnvio.Fallido, Intentos = 3, Creado = DateTime.UtcNow, Actualizado = DateTime.UtcNow,
        };
        db.Add(viejo); db.SaveChanges();
        var abierto = new EnvioPrevio(viejo.Id, EstadoEnvio.Fallido, "AMBULATORIO", "ambulatorio", null, EnviosZendeskTipo.OrigenRevision, viejo.Actualizado, null);

        var (tanda, _) = await svc.AnotarAsync(AccionTanda.Enviar, "Sobre NA-1", null, new[] { Linea("NA-1", 1, CasoEnvio.Va, abierto: abierto) },
                                               new Dictionary<long, string>(), "nvalle", default);

        var e = Assert.Single(db.Set<TipoReembolsoEnvio>());
        Assert.Equal(viejo.Id, e.Id);
        Assert.Equal("HOSPITALARIO", e.Categoria);
        Assert.Equal(EstadoEnvio.Pendiente, e.Estado);
        Assert.Equal(0, e.Intentos);
        Assert.Equal(tanda!.Id, e.Tanda);
        Assert.Contains("reemplaza", db.Set<TipoReembolsoEnvioIntento>().Single().Mensaje);
    }

    [Fact]
    public async Task Volver_atras_anota_lo_de_antes_y_que_solo_se_cambie_si_sigue_lo_de_Nexus()
    {
        var (svc, db) = Servicio(escribir: true);
        var escrito = new EnvioPrevio(9, EstadoEnvio.Escrito, "HOSPITALARIO", "hospitalario", "ambulatorio", EnviosZendeskTipo.OrigenManual, DateTime.UtcNow, DateTime.UtcNow);
        var l = new LineaPlan(new CandidatoEnvio
        {
            NumeroSobre = "NA-1", Ticket = 1, Categoria = "AMBULATORIO", Valor = "ambulatorio", Deshace = escrito, ZendeskValor = "hospitalario",
        }, CasoEnvio.Va, "vuelve a «Ambulatorio»");

        var (tanda, _) = await svc.AnotarAsync(AccionTanda.Deshacer, "Envíos a Zendesk · 1 marcado", null, new[] { l }, new Dictionary<long, string>(), "nvalle", default);

        var e = Assert.Single(db.Set<TipoReembolsoEnvio>());
        Assert.Equal(EnviosZendeskTipo.OrigenDeshacer, e.Origen);
        Assert.Equal("ambulatorio", e.ValorZendesk);
        Assert.True(e.Sobrescribir);
        Assert.Equal("hospitalario", e.ValorVisto);
        Assert.Equal(9, e.Deshace);
        Assert.Equal(0, tanda!.Sobrescriben);
    }

    [Fact]
    public async Task Cancelar_la_tanda_deja_lo_escrito_y_cancela_lo_que_falta()
    {
        var (svc, db) = Servicio(escribir: true);
        var (tanda, _) = await svc.AnotarAsync(AccionTanda.Enviar, "Corrida 1", 1,
            new[] { Linea("NA-1", 1, CasoEnvio.Va), Linea("NA-2", 2, CasoEnvio.Va) }, new Dictionary<long, string>(), "nvalle", default);
        var uno = db.Set<TipoReembolsoEnvio>().Single(e => e.NumeroSobre == "NA-1");
        uno.Estado = EstadoEnvio.Escrito; db.SaveChanges();

        Assert.Equal(1, await svc.CancelarTandaAsync(tanda!.Id, "nvalle"));
        Assert.Equal(EstadoEnvio.Escrito, db.Set<TipoReembolsoEnvio>().Single(e => e.NumeroSobre == "NA-1").Estado);
        Assert.Equal(EstadoEnvio.Cancelado, db.Set<TipoReembolsoEnvio>().Single(e => e.NumeroSobre == "NA-2").Estado);
    }
}
