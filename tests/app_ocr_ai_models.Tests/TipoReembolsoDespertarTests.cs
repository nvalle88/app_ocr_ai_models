using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services.TipoReembolso;
using app_tramites.Controllers.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using D = app_ocr_ai_models.Services.TipoReembolso.ColaTipoReembolso.Despertar;

namespace app_ocr_ai_models.Tests;

/// <summary>
/// La revisión automática la despierta una Logic App de Azure; Nexus decide si toca una corrida y, si toca, la anota sin
/// leer la bandeja (eso va por detrás). Y el tope de la corrida: lo que pasa del tope no se toca.
/// </summary>
public class TipoReembolsoDespertarTests
{
    private static readonly DateTime Ahora = new(2026, 12, 7, 15, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Apagada_no_lanza_nada() =>
        Assert.Equal(D.Apagado, ColaTipoReembolso.Decidir(false, false, null, 60, Ahora));

    [Fact]
    public void Con_una_corrida_en_curso_espera() =>
        Assert.Equal(D.EnCurso, ColaTipoReembolso.Decidir(true, true, null, 60, Ahora));

    [Fact]
    public void Antes_de_los_minutos_todavia_no_toca()
    {
        Assert.Equal(D.NoToca, ColaTipoReembolso.Decidir(true, false, Ahora.AddMinutes(-59), 60, Ahora));
        Assert.Equal(D.Anotada, ColaTipoReembolso.Decidir(true, false, Ahora.AddMinutes(-60), 60, Ahora));
        Assert.Equal(D.Anotada, ColaTipoReembolso.Decidir(true, false, null, 60, Ahora));   // nunca corrió
    }

    [Fact]
    public void El_intervalo_nunca_baja_de_cinco_minutos() =>
        Assert.Equal(D.NoToca, ColaTipoReembolso.Decidir(true, false, Ahora.AddMinutes(-3), 0, Ahora));

    [Fact]
    public void El_tope_cero_es_sin_tope()
    {
        Assert.False(ColaTipoReembolso.LlegoAlTope(9999, 0, 9999, 0));
        Assert.False(ColaTipoReembolso.LlegoAlTope(199, 200, 0, 200));
        Assert.True(ColaTipoReembolso.LlegoAlTope(200, 200, 0, 200));    // 200 sobres leídos
        Assert.True(ColaTipoReembolso.LlegoAlTope(10, 200, 200, 200));   // 200 preguntas a la IA
    }

    [Fact]
    public void Sin_clave_configurada_no_entra_nadie()
    {
        Assert.False(TipoReembolsoApiController.ClaveValida(null, "x"));
        Assert.False(TipoReembolsoApiController.ClaveValida("", ""));
        Assert.False(TipoReembolsoApiController.ClaveValida("secreta", "otra"));
        Assert.False(TipoReembolsoApiController.ClaveValida("secreta", null));
        Assert.True(TipoReembolsoApiController.ClaveValida("secreta", "secreta"));
    }

    private static (ColaTipoReembolso Cola, IServiceProvider Sp) Cola(params (string Clave, string Valor)[] parametros)
    {
        var nombre = "despertar-" + Guid.NewGuid();
        var sp = new ServiceCollection()
            .AddDbContext<ApplicationDbContext>(o => o.UseInMemoryDatabase(nombre))
            .BuildServiceProvider();
        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            foreach (var (c, v) in parametros) db.Add(new TipoReembolsoParametro { Clave = c, Valor = v });
            db.SaveChanges();
        }
        return (new ColaTipoReembolso(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<ColaTipoReembolso>.Instance), sp);
    }

    private static List<TipoReembolsoLote> Lotes(IServiceProvider sp)
    {
        using var scope = sp.CreateScope();
        return scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Set<TipoReembolsoLote>().AsNoTracking().ToList();
    }

    [Fact]
    public async Task Si_toca_anota_la_corrida_sin_leer_la_bandeja_y_la_siguiente_espera()
    {
        var (cola, sp) = Cola(("AUTO_ACTIVO", "1"), ("AUTO_INTERVALO_MINUTOS", "60"), ("VISTA_BANDEJA", "123"),
                              ("AUTO_LEER_OCR", "1"), ("AUTO_USAR_IA", "1"));

        var (que, lote) = await cola.DespertarAsync();
        Assert.Equal(D.Anotada, que);
        var l = Assert.Single(Lotes(sp));
        Assert.Equal(lote, l.Id);
        Assert.Equal("AUTOMATICO", l.Fuente);
        Assert.Equal("123", l.Referencia);
        Assert.Equal(EstadosLote.EnCola, l.Estado);
        Assert.Equal(0, l.Total);                         // la bandeja todavía no se leyó: se lee por detrás
        Assert.True(l.LeerOcr && l.UsarIa);

        Assert.Equal(D.EnCurso, (await cola.DespertarAsync()).Que);   // la primera sigue en cola: no se anota otra
        Assert.Single(Lotes(sp));
    }

    [Fact]
    public async Task Apagada_no_anota_nada()
    {
        var (cola, sp) = Cola(("AUTO_ACTIVO", "0"));
        Assert.Equal(D.Apagado, (await cola.DespertarAsync()).Que);
        Assert.Empty(Lotes(sp));
    }

    [Fact]
    public async Task Una_corrida_a_mano_reciente_no_frena_a_la_automatica_pero_una_automatica_reciente_si()
    {
        var (cola, sp) = Cola(("AUTO_ACTIVO", "1"), ("AUTO_INTERVALO_MINUTOS", "60"));
        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Add(new TipoReembolsoLote { Fuente = "VISTA", Usuario = "x", Creado = DateTime.UtcNow, Estado = EstadosLote.Terminado });
            db.Add(new TipoReembolsoLote { Fuente = "AUTOMATICO", Usuario = "automático", Creado = DateTime.UtcNow.AddMinutes(-10), Estado = EstadosLote.Terminado });
            db.SaveChanges();
        }
        Assert.Equal(D.NoToca, (await cola.DespertarAsync()).Que);
        Assert.Equal(2, Lotes(sp).Count);
    }

    // Producción, 7-dic-2026: la vista de Zendesk trajo el ticket 10208611 en dos páginas y la corrida falló al guardar.
    [Fact]
    public void Un_ticket_repetido_en_la_bandeja_entra_una_sola_vez()
    {
        var r = ColaTipoReembolso.UnoPorTicket(new[]
        {
            new TicketBandeja { Ticket = 1, NumeroSobre = "NA-1" },
            new TicketBandeja { Ticket = 2, NumeroSobre = "NA-2" },
            new TicketBandeja { Ticket = 1, NumeroSobre = "NA-1-otra" },
        });
        Assert.Equal(new long[] { 1, 2 }, r.Select(x => x.Ticket));
        Assert.Equal("NA-1", r[0].NumeroSobre);   // se queda el primero
    }

    [Fact]
    public async Task Una_corrida_con_tickets_repetidos_los_guarda_una_vez()
    {
        var (cola, sp) = Cola();
        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var id = await cola.CrearAsync(db, "CSV", "x.csv", new[]
        {
            new TicketBandeja { Ticket = 7 }, new TicketBandeja { Ticket = 7 }, new TicketBandeja { Ticket = 8 },
        }, "x", true, false);
        Assert.Equal(2, db.Set<TipoReembolsoLoteItem>().Count(i => i.LoteId == id));
        Assert.Equal(2, db.Set<TipoReembolsoLote>().Single(l => l.Id == id).Total);
    }
}
