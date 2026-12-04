using app_ocr_ai_models.Services.TipoReembolso;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Paso 4 (IA) y lectura de la bandeja de Zendesk del clasificador de tipo de reembolso.
// =============================================================================
public class TipoReembolsoIaYBandejaTests
{
    private static readonly TipoReembolsoCategoria[] Cats =
    {
        new() { Codigo = "AMBULATORIO", Nombre = "Ambulatorio", ValorZendesk = "ambulatorio" },
        new() { Codigo = "HOSPITALARIO", Nombre = "Hospitalario", ValorZendesk = "hospitalario" },
        new() { Codigo = "HOSPITAL_DIA", Nombre = "Hospital del día", ValorZendesk = "hospital_del_día34" },
        new() { Codigo = "HH", Nombre = "HH", ValorZendesk = "hospital_del_dia_hh" },
        new() { Codigo = "MIXTO", Nombre = "Mixto", ValorZendesk = "mixto" },
        new() { Codigo = "ONCO", Nombre = "Onco", ValorZendesk = "onco" },
    };

    private static DatosSobreTipo Sobre(params string[] textos) => new()
    {
        NumeroSobre = "NA-1", FechaSobre = new DateTime(2026, 11, 10), Valor = 1800, Categorias = new() { "ATE_HOS" },
        Documentos = textos.Select((t, i) => ($"doc{i}", t)).ToList(),
    };

    [Fact]
    public void La_respuesta_se_lee_aunque_venga_con_texto_alrededor()
    {
        var ev = IaTipoReembolso.Interpretar("Claro:\n```json\n{\"categoria\":\"hospital_dia\",\"confianza\":85,\"razon\":\"Cirugía ambulatoria.\",\"citas\":[\"alta el mismo día\"]}\n```");
        Assert.NotNull(ev);
        Assert.Equal("HOSPITAL_DIA", ev!.Categoria);
        Assert.Equal(0.85m, ev.Confianza);
        Assert.Single(ev.Citas);
    }

    [Fact]
    public void Onco_o_una_categoria_inventada_no_se_aceptan()
    {
        Assert.Equal(IaTipoReembolso.Ninguna, IaTipoReembolso.Interpretar("{\"categoria\":\"ONCO\",\"confianza\":0.99}")!.Categoria);
        Assert.Equal(IaTipoReembolso.Ninguna, IaTipoReembolso.Interpretar("{\"categoria\":\"URGENCIA\",\"confianza\":0.9}")!.Categoria);
        Assert.Null(IaTipoReembolso.Interpretar("no sé"));
    }

    [Fact]
    public void Una_cita_que_no_esta_en_el_documento_se_descarta_y_baja_la_confianza()
    {
        var s = Sobre("EPICRISIS\nFecha de ingreso: 03/11/2026\nPaciente permanece hospitalizado dos noches");
        var ev = new EvidenciaIa { Categoria = "HOSPITALARIO", Confianza = 0.95m, Citas = { "Paciente permanece HOSPITALIZADO dos noches", "estuvo cinco días en UCI" } };
        IaTipoReembolso.VerificarCitas(ev, s);
        Assert.Equal(new[] { "Paciente permanece HOSPITALIZADO dos noches" }, ev.Citas);
        Assert.Equal(0.95m, ev.Confianza);

        var inventada = new EvidenciaIa { Categoria = "HOSPITALARIO", Confianza = 0.95m, Citas = { "estuvo cinco días en UCI" } };
        IaTipoReembolso.VerificarCitas(inventada, s);
        Assert.Empty(inventada.Citas);
        Assert.Equal(0.5m, inventada.Confianza);
    }

    [Fact]
    public void El_mensaje_respeta_el_tope_y_pone_primero_lo_que_habla_de_la_atencion()
    {
        var relleno = string.Join("\n", Enumerable.Range(0, 3000).Select(i => $"item {i} paracetamol 500 mg"));
        var s = Sobre(relleno, "PROTOCOLO OPERATORIO\nFecha de ingreso 04/11/2026\nFecha de alta 04/11/2026");
        var motor = new ResultadoTipo { Explicacion = "Ni los datos del sobre ni el texto OCR alcanzan para decidir." };
        var msg = IaTipoReembolso.ArmarMensaje(s, motor, new ConfiguracionTipoReembolso(), 4000);
        Assert.True(msg.Length < 7000, $"El mensaje mide {msg.Length}");
        Assert.True(msg.IndexOf("PROTOCOLO OPERATORIO", StringComparison.Ordinal) < msg.IndexOf("paracetamol", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Hospital del día HH", "HH")]
    [InlineData("hospital_del_dia_hh", "HH")]
    [InlineData("Hospital del día", "HOSPITAL_DIA")]
    [InlineData("hospital_del_día34", "HOSPITAL_DIA")]
    [InlineData("Onco", "ONCO")]
    [InlineData("", null)]
    [InlineData("otra cosa", null)]
    public void El_tipo_de_Zendesk_se_reconoce_por_valor_o_por_nombre_visible(string texto, string? codigo) =>
        Assert.Equal(codigo, BandejaZendesk.CodigoDeTexto(texto, Cats));

    [Theory]
    [InlineData("46,54", 46.54)]
    [InlineData("142.79", 142.79)]
    [InlineData("1.234,50", 1234.50)]
    [InlineData("1,234.50", 1234.50)]
    public void El_valor_se_lee_con_coma_o_punto(string texto, double valor) =>
        Assert.Equal((decimal)valor, BandejaZendesk.Numero(texto));

    [Fact]
    public void El_csv_de_la_vista_se_lee_por_nombre_de_columna()
    {
        const string csv = "\"ID\",\"Estado del ticket\",\"Número de Sobre\",\"Agente asignado\",\"Nombre y Apellido del Beneficiario\",\"Valor Presentado en el Reembolso \",\"Tipo de reembolso automático\",\"Tipo de Reembolso\"\n" +
                           "\"10204172\",\"Abierto\",\"NA-3080832\",\"\",\"Luciana, Moya\",\"142.79\",\"semi\",\"\"\n" +
                           "\"10204170\",\"En espera\",\"na-3080830\",\"Ana Pérez\",\"Juan \"\"JJ\"\" Ruiz\",\"3.500,00\",\"\",\"Hospital del día HH\"\n" +
                           "\"10204170\",\"En espera\",\"NA-3080830\",\"\",\"\",\"\",\"\",\"\"\n";
        var t = BandejaZendesk.LeerCsv(csv, Cats);
        Assert.Equal(2, t.Count);
        Assert.Equal(("NA-3080832", "Luciana, Moya", 142.79m, (string?)null), (t[0].NumeroSobre, t[0].Beneficiario, t[0].Valor!.Value, t[0].CategoriaZendesk));
        Assert.Equal(("NA-3080830", "Juan \"JJ\" Ruiz", 3500m, "HH", "Ana Pérez"), (t[1].NumeroSobre, t[1].Beneficiario, t[1].Valor!.Value, t[1].CategoriaZendesk, t[1].Agente));
    }

    [Fact]
    public void El_csv_real_del_3_de_diciembre_se_lee_completo()
    {
        var ruta = Environment.GetEnvironmentVariable("CSV_BANDEJA_RON");
        if (string.IsNullOrEmpty(ruta) || !File.Exists(ruta)) return;   // solo en la máquina que tiene el archivo
        var t = BandejaZendesk.LeerCsv(File.ReadAllText(ruta), Cats);
        Assert.Equal(3623, t.Count);
        // Tres tickets de la vista no traen número de sobre (la corrida los cuenta como «sin sobre»).
        Assert.Equal(3, t.Count(x => string.IsNullOrEmpty(x.NumeroSobre)));
        Assert.Equal(63, t.Count(x => x.CategoriaZendesk == "ONCO"));
        Assert.Equal(7, t.Count(x => x.CategoriaZendesk == "HH"));
        Assert.Equal(2, t.Count(x => x.CategoriaZendesk == "HOSPITAL_DIA"));
        Assert.Equal(3490, t.Count(x => x.CategoriaZendesk == null));
    }
}
