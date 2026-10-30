using System.Text.Json;
using app_ocr_ai_models.Services.Sobres;
using Xunit;

namespace app_ocr_ai_models.Tests;

/// <summary>Lo que pasó con el reembolso de un sobre anterior, leído de los comentarios de su ticket de Zendesk.</summary>
public class GestionSobrePrevioTests
{
    // Un ticket como los de reembolso (medido en 40 el 30-oct-2026): el envío del cliente con sus documentos, notas automáticas de
    // Shift y Armonix, la nota del auditor, un pedido de documentos, lo que mandó el cliente y la respuesta final con la carta.
    private const string Ticket = """
    {
      "users": [
        { "id": 1, "name": "Cliente", "role": "end-user" },
        { "id": 2, "name": "Integración", "role": "admin" },
        { "id": 3, "name": "Auditora Uno", "role": "agent" }
      ],
      "comments": [
        { "author_id": 1, "public": true, "created_at": "2026-09-23T15:00:00Z", "plain_body": "E789 - TRASTORNO DEL METABOLISMO",
          "attachments": [ { "id": 11, "file_name": "NA-1-Sierra-IND-9-1.pdf", "content_type": "application/pdf", "content_url": "https://z/11" } ] },
        { "author_id": 2, "public": false, "created_at": "2026-09-23T15:05:00Z", "plain_body": "📋 Resumen ✅ Factura validada con XML: 1",
          "attachments": [ { "id": 12, "file_name": "NA-1-Sierra-IND-9-2.pdf", "content_type": "application/pdf", "content_url": "https://z/12" } ] },
        { "author_id": 2, "public": false, "created_at": "2026-09-23T15:06:00Z", "plain_body": "Auditoria Basada en Riesgo ⚪ Indeterminado." },
        { "author_id": 2, "public": false, "created_at": "2026-09-23T15:07:00Z", "plain_body": "Sincronizacion exitosa en Armonix" },
        { "author_id": 2, "public": false, "created_at": "2026-09-23T15:08:00Z", "plain_body": "Se ha completado 1 intento(s) de reprocesar shift" },
        { "author_id": 3, "public": false, "created_at": "2026-09-24T10:00:00Z", "plain_body": "Se audita caso corresponde a gastos ambulatorios por E789" },
        { "author_id": 3, "public": true, "created_at": "2026-09-24T10:05:00Z", "plain_body": "Estimado cliente, para continuar con el análisis requiere los siguientes documentos:\n• Historia clínica" },
        { "author_id": 1, "public": true, "created_at": "2026-09-25T09:00:00Z", "plain_body": "Adjunto lo solicitado",
          "attachments": [ { "id": 13, "file_name": "historia.pdf", "content_type": "application/pdf", "content_url": "https://z/13" } ] },
        { "author_id": 2, "public": true, "created_at": "2026-09-26T12:00:00Z", "plain_body": "Por medio de la presente, le informamos la liquidación",
          "attachments": [ { "id": 14, "file_name": "carta.pdf", "content_type": "application/pdf", "content_url": "https://z/14" } ] }
      ]
    }
    """;

    [Fact]
    public void Muestra_lo_de_las_personas_sin_las_notas_automaticas()
    {
        using var d = JsonDocument.Parse(Ticket);
        var (g, direcciones) = VinculoSobreService.Gestion(d.RootElement, 99);

        // De cinco notas internas, una la escribió una persona.
        Assert.Equal("Se audita caso corresponde a gastos ambulatorios por E789", g.Notas.Single().Texto);
        Assert.Equal("Auditora Uno", g.Notas[0].Autor);
        // Se pidieron documentos y el cliente respondió.
        Assert.NotNull(g.PidioDocumentos);
        Assert.Equal(new[] { "Historia clínica" }, g.PidioDocumentos!.Items);
        Assert.True(g.PidioDocumentos.RespuestaDelAfiliado);
        // Lo que mandó después, sin las copias de Shift (son de una nota automática) ni lo del envío (está en M-Files).
        Assert.Equal(13, g.Llegaron.Single().Adjuntos.Single().Id);
        Assert.True(g.Llegaron[0].DelAfiliado);
        // La última respuesta al cliente, con su carta.
        Assert.StartsWith("Por medio de la presente", g.Respuesta!.Texto);
        Assert.Equal(14, g.Respuesta.Adjuntos.Single().Id);
        // Cada documento queda con su dirección para abrirlo sin volver a leer el ticket.
        Assert.Equal(4, direcciones.Count);
        Assert.False(g.Vacia);
    }

    [Fact]
    public void Las_notas_largas_llegan_enteras_para_buscar_en_todo_su_texto()
    {
        var largo = string.Join("\n", Enumerable.Range(1, 40).Select(i => $"Renglón {i} de la nota del auditor"));
        var json = JsonSerializer.Serialize(new
        {
            users = new[] { new { id = 1, role = "end-user" }, new { id = 3, role = "agent" } },
            comments = new object[] { new { author_id = 1, @public = true, plain_body = "envío" }, new { author_id = 3, @public = false, plain_body = largo } },
        });
        using var d = JsonDocument.Parse(json);
        var nota = VinculoSobreService.Gestion(d.RootElement, 1).Gestion.Notas.Single().Texto!;
        Assert.Contains("Renglón 40 de la nota del auditor", nota);   // antes se cortaba en 400 caracteres
    }

    [Fact]
    public void Un_ticket_solo_con_el_envio_y_notas_automaticas_no_tiene_nada_que_mostrar()
    {
        using var d = JsonDocument.Parse("""
        { "users": [ { "id": 1, "role": "end-user" }, { "id": 2, "role": "admin" } ],
          "comments": [ { "author_id": 1, "public": true, "plain_body": "M545 - LUMBAGO" },
                        { "author_id": 2, "public": false, "plain_body": "Sincronizacion exitosa en Armonix" } ] }
        """);
        Assert.True(VinculoSobreService.Gestion(d.RootElement, 1).Gestion.Vacia);
    }
}
