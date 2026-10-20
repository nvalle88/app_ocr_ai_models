using app_ocr_ai_models.Services.Afiliado;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// El recorrido de contratos del paciente: agrupa los paquetes de empresa, dice qué lo cubría el día de la atención, desde
// cuándo tiene cobertura de salud sin interrupción y qué cambia en otro contrato frente al del caso. Estructura, fechas,
// productos y motivos de una persona real con 17 contratos (19-oct-2026); nombres inventados.
// =============================================================================
public class RecorridoContratosTests
{
    private const int Ella = 5517450, Conyuge = 5567038;

    private static ContratoDePersona C(string prod, int num, string plan, string nombrePlan, int estado, string ini, string fin, int motivo,
                                       int empresa, int titular, int relacion, int estadoBenef, string incl, string? excl, string? motivoNombre = null) =>
        new("COSTA", prod, null, num, plan, 1, nombrePlan, estado, estado == 1 ? "Activo" : "Anulado", D(ini), D(fin), motivo, motivoNombre,
            empresa, empresa > 1 ? "EMPRESA " + empresa : "SALUD INDIVIDUALES S.A.", 0, false, titular, titular == Ella ? null : "LUIS PAREDES VERA",
            relacion, relacion == 1 ? "TITULAR" : "CONYUGE", estadoBenef, D(incl), excl == null ? null : D(excl));

    private static DateTime D(string s) => DateTime.Parse(s);

    private static readonly List<ContratoDePersona> Diecisiete = new()
    {
        C("COR", 5432296, "AT0501051007", "PLAN $ 8.000 RENOVACION 2016-2017", 2, "2013-09-02", "2016-11-01", 39, 5070186, Ella, 1, 2, "2013-09-02", "2016-11-01", "CORPORATIVO SALUD NO RENOVACION ANUL.CLIENTE"),
        C("IND", 754304, "ESEN-S", "ESENCIAL", 2, "2016-10-19", "2024-09-19", 415, 1, Ella, 1, 2, "2016-10-19", "2024-09-19", "VIAJE"),
        C("ONC", 4124095, "PRE2015", "ONC.PREMIUM 2015", 1, "2020-08-27", "2027-08-27", 0, 1, Ella, 1, 2, "2020-08-27", "2021-09-27"),
        C("TRA", 5619651, "A10570869356", "SUSCRIPCION TRAVEL", 2, "2021-06-01", "2022-02-14", 41, 5010671, Conyuge, 2, 2, "2021-06-01", "2022-02-14"),
        C("EXE", 5619650, "AF0570869355", "SUSCRIPCION EXEQUIAL", 2, "2021-06-01", "2022-02-14", 41, 5010671, Conyuge, 2, 2, "2021-06-01", "2022-02-14"),
        C("COR", 5619649, "AF0570869351", "SUSCRIPCION PLAN $15.000", 2, "2021-06-01", "2022-02-14", 41, 5010671, Conyuge, 2, 2, "2021-06-01", "2022-02-14", "DEJARON DE TRABAJAR EN LA EMPRESA ANUL.CLIENT"),
        C("COR", 5635436, "AF0570869383", "EXTENSION 1-6-2023 1-7-2023", 2, "2022-03-07", "2023-07-01", 409, 5010676, Conyuge, 2, 2, "2022-03-07", "2023-07-01"),
        C("EXE", 5635437, "AF0570869370", "EXTENSION", 2, "2022-03-07", "2023-07-01", 409, 5010676, Conyuge, 2, 2, "2022-03-07", "2023-07-01"),
        C("DEN", 5635438, "AF0570869371", "EXTENSION", 2, "2022-03-07", "2023-07-01", 409, 5010676, Conyuge, 2, 2, "2022-03-07", "2023-07-01"),
        C("TRA", 5635439, "AF0570869372", "EXTENSION", 2, "2022-03-07", "2023-07-01", 409, 5010676, Conyuge, 2, 2, "2022-03-07", "2023-07-01"),
        C("IND", 267714, "MASVLT+F", "Master Titular + Familia Venta Libre (Dental)", 2, "2022-03-24", "2024-05-24", 1, 1, Conyuge, 2, 2, "2022-03-24", "2024-05-24"),
        C("COR", 5680854, "AF0570876298", "RENOVACION 1-12-2025 1-12-2026", 1, "2023-10-01", "2026-12-01", 0, 5010914, Ella, 1, 1, "2023-10-01", "2026-12-01"),
        C("EXE", 5680855, "AF0570876300", "RENOVACION", 1, "2023-10-01", "2026-12-01", 0, 5010914, Ella, 1, 1, "2023-10-01", "2026-12-01"),
        C("COR", 40943682, "AF0570869352", "RENOVACION 1-6-2026 1-6-2027", 1, "2024-05-15", "2027-06-01", 0, 5010671, Conyuge, 2, 1, "2024-05-15", "2027-06-01"),
        C("EXE", 40943683, "AF0570869355", "RENOVACION", 1, "2024-05-15", "2027-06-01", 0, 5010671, Conyuge, 2, 1, "2024-05-15", "2027-06-01"),
        C("TRA", 40943684, "AF0570869356", "RENOVACION", 1, "2024-05-15", "2027-06-01", 0, 5010671, Conyuge, 2, 1, "2024-05-15", "2027-06-01"),
        C("ONC", 4514362, "OPTIMUS500-10K-PLUS", "Optimus 500K Plus", 1, "2026-02-16", "2027-02-16", 0, 1, Ella, 1, 1, "2026-02-16", "2027-02-16"),
    };

    private static RecorridoContratos Armar(DateTime? atencion = null) =>
        RecorridoContratosService.Armar(Diecisiete, Ella, D("2026-10-19"), atencion ?? D("2026-08-28"), ("Costa", "COR", 5680854));

    [Fact]
    public void Los_paquetes_de_empresa_van_en_la_fila_de_su_corporativo()
    {
        var r = Armar();
        Assert.Equal(17, r.Contratos);
        Assert.Equal(9, r.Filas.Count);   // 8 de salud + el dental de venta libre suelto
        Assert.Equal(new[] { "Exequial 5635437", "Dental 5635438", "Travel 5635439" },
                     r.Filas.Single(f => f.C.Numero == 5635436).Acompanan.Select(a => RecorridoContratosService.NombreProducto(a) + " " + a.Numero));
        Assert.Equal("servicio", r.Filas.Single(f => f.C.Numero == 267714).Clase);   // IND, pero su plan es dental
        Assert.Equal("servicio", r.Filas[^1].Clase);                                // los servicios sueltos, al final
    }

    [Fact]
    public void El_dia_de_la_atencion_la_cubrian_tres_contratos_de_salud()
    {
        var r = Armar();
        Assert.Equal(new[] { 5680854, 40943682, 4514362 }, r.Cubrian.Select(f => f.C.Numero));
        Assert.True(r.Filas.Single(f => f.C.Numero == 5680854).EsDelCaso);
        Assert.Equal(1, r.Filas.Count(f => f.EsDelCaso));
    }

    [Fact]
    public void Excluida_de_un_contrato_que_sigue_activo_no_la_cubre()
    {
        var onc = Armar().Filas.Single(f => f.C.Numero == 4124095);
        Assert.False(onc.Abierto);
        Assert.True(onc.SigueSinEl);
        Assert.Equal(D("2021-09-27"), onc.Hasta);
        Assert.False(onc.CubriaReferencia);
        Assert.Equal("Salió del contrato", onc.ComoTermino);
    }

    [Fact]
    public void Cobertura_de_salud_sin_interrupcion_desde_2013()
    {
        var r = Armar();
        Assert.Equal(D("2013-09-02"), r.SinInterrupcionDesde);
        Assert.Null(r.UltimoHueco);
    }

    [Fact]
    public void Un_hueco_sin_cobertura_se_dice_con_sus_fechas()
    {
        var dos = new List<ContratoDePersona>
        {
            C("IND", 1, "ESEN-S", "ESENCIAL", 2, "2020-01-01", "2021-01-01", 1, 1, Ella, 1, 2, "2020-01-01", "2021-01-01"),
            C("IND", 2, "ESEN-S", "ESENCIAL", 1, "2021-06-01", "2027-06-01", 0, 1, Ella, 1, 1, "2021-06-01", "2027-06-01"),
        };
        var r = RecorridoContratosService.Armar(dos, Ella, D("2026-10-19"), D("2026-08-28"));
        Assert.Equal(D("2021-06-01"), r.SinInterrupcionDesde);
        Assert.Equal((D("2021-01-01"), D("2021-06-01")), r.UltimoHueco);
    }

    [Fact]
    public void Sin_cobertura_el_dia_de_la_atencion()
    {
        var r = RecorridoContratosService.Armar(Diecisiete.Take(2).ToList(), Ella, D("2026-10-19"), D("2026-08-28"));
        Assert.Empty(r.Cubrian);
        Assert.Null(r.SinInterrupcionDesde);
        Assert.Equal(D("2024-09-19"), r.UltimoHueco!.Value.Desde);
    }

    [Fact]
    public void Titular_en_cinco_y_dependiente_en_tres_de_salud()
    {
        var r = Armar();
        Assert.Equal(5, r.ComoTitular);
        Assert.Equal(3, r.ComoDependiente);
        Assert.Equal("Cónyuge de Luis Paredes Vera", r.Filas.Single(f => f.C.Numero == 40943682).Papel);
    }

    [Theory]
    [InlineData("DEJARON DE TRABAJAR EN LA EMPRESA ANUL.CLIENT", "dejaron de trabajar en la empresa")]
    [InlineData("CORPORATIVO SALUD NO RENOVACION ANUL.CLIENTE", "corporativo salud no renovacion")]
    [InlineData("VIAJE", "viaje")]
    [InlineData(null, "sin motivo registrado")]
    public void El_motivo_se_dice_sin_las_colas_del_catalogo(string? motivo, string esperado) =>
        Assert.Equal(esperado, RecorridoContratosService.Motivo(motivo));

    [Theory]
    [InlineData("28/08/2026", "2026-08-28")]
    [InlineData("2026-08-28", "2026-08-28")]
    [InlineData("Atención del 3-9-2026 en Quito", "2026-09-03")]
    public void La_fecha_de_la_atencion_sale_del_texto_del_dictamen(string texto, string esperada) =>
        Assert.Equal(D(esperada), RecorridoContratosService.FechaDe(texto));

    [Theory]
    [InlineData("No consta")]
    [InlineData("31/02/2026")]
    [InlineData(null)]
    public void Sin_fecha_legible_no_se_inventa(string? texto) => Assert.Null(RecorridoContratosService.FechaDe(texto));

    [Theory]
    [InlineData("PRODUCTOS METALURGICOS S.A.", "Productos Metalurgicos S.A.")]
    [InlineData("LG ELECTRONICS PANAMA S.A.", "LG Electronics Panama S.A.")]
    [InlineData("Optimus 500K Plus", "Optimus 500K Plus")]
    public void Los_nombres_en_mayusculas_se_escriben_como_nombre(string entrada, string esperado) =>
        Assert.Equal(esperado, RecorridoContratosService.Nombre(entrada));

    [Fact]
    public void El_chip_cuenta_los_contratos_de_salud_por_el_estado_del_paciente()
    {
        // 8 de salud: 3 activos (el corporativo del caso, el de la empresa del cónyuge y el Optimus), 4 anulados y el Oncocare
        // del que salió (sigue activo con otros). El dental de venta libre es un servicio: no cuenta.
        var r = Armar();
        Assert.Equal(new[] { ("Activo", 3), ("Anulado", 4), ("Salió del contrato", 1) }, r.PorEstado.Select(e => (e.Estado, e.Cuantos)));
        Assert.Equal("Salió del contrato", r.Filas.Single(f => f.C.Numero == 4124095).EstadoPaciente);
        Assert.Equal("Activo", r.Filas.Single(f => f.C.Numero == 5680854).EstadoPaciente);
    }

    [Fact]
    public void Las_preexistencias_se_escriben_como_las_escribe_el_medico()
    {
        Assert.Equal("E78.0", RecorridoContratosService.Cie("e780"));
        Assert.Equal("J30", RecorridoContratosService.Cie("j30"));
        Assert.Equal("hallazgo", RecorridoContratosService.TipoPreexistencia(3));
    }

    [Fact]
    public void Cada_plan_se_nombra_como_lo_dice_el_auditor()
    {
        // Un corporativo, por su empresa (el nombre de su plan es el del periodo: «RENOVACION 1-12-2025 1-12-2026»); un
        // oncológico o un individual, por su plan.
        var r = Armar();
        var caso = r.Filas.Single(f => f.C.Numero == 5680854);
        Assert.Equal("Corporativo de Empresa 5010914", caso.NombreDelPlan);
        Assert.Equal("Plan corporativo", caso.TipoDePlan);
        Assert.Equal("fa-building", caso.Icono);
        var onc = r.Filas.Single(f => f.C.Numero == 4514362);
        Assert.Equal("Optimus 500K Plus", onc.NombreDelPlan);
        Assert.Equal("Plan oncológico", onc.TipoDePlan);
        Assert.Equal("Esencial", r.Filas.Single(f => f.C.Numero == 754304).NombreDelPlan);
        // Un nombre comercial igual al código es el nombre del plan, no se cambia por el producto (NA-2848858: STAR15LITE-70).
        var star = RecorridoContratosService.Armar(new List<ContratoDePersona>
        {
            C("IND", 4318789, "STAR15LITE-70", "STAR15LITE-70", 1, "2025-06-16", "2027-06-16", 0, 1, Ella, 1, 1, "2025-06-16", null)
        }, Ella, D("2026-10-20"), D("2026-06-15")).Filas.Single();
        Assert.Equal("Star15lite-70", star.NombreDelPlan);
        Assert.Equal("Servicio, no es de salud", r.Filas.Single(f => f.C.Numero == 267714).TipoDePlan);
    }

    [Fact]
    public void Los_contratos_de_otra_ficha_de_la_misma_cedula_se_marcan()
    {
        // La misma persona en dos fichas de Armonix (2666c338): un individual en la del caso y un corporativo activo, como
        // titular, en la otra. El titular se mide contra la ficha de ESE contrato, no contra la del caso.
        const int otra = 768598;
        var dos = new List<ContratoDePersona>
        {
            C("IND", 724016, "N5-D-C", "ELITE 5D", 1, "2015-01-12", "2027-05-12", 0, 1, Ella, 1, 1, "2015-01-12", null) with { Ficha = Ella },
            C("COR", 1397212, "AF1", "RENOVACION", 1, "2019-06-01", "2027-06-01", 0, 5010914, otra, 1, 1, "2019-06-01", null) with { Ficha = otra },
        };
        var r = RecorridoContratosService.Armar(dos, Ella, D("2026-10-20"), D("2026-09-01"));
        var cor = r.Filas.Single(f => f.C.Numero == 1397212);
        Assert.True(cor.OtraFicha);
        Assert.True(cor.EsTitular);
        Assert.False(r.Filas.Single(f => f.C.Numero == 724016).OtraFicha);
        Assert.Equal(2, r.Cubrian.Count);   // los dos lo cubrían ese día: doble cobertura que con una sola ficha no se veía
        Assert.Equal(2, r.FichasUsadas);
    }

    [Fact]
    public void Se_busca_por_el_documento_de_su_tipo_y_nunca_a_un_por_nacer()
    {
        static (string?, string?, char, string) B(string? ced, string? pas, bool? esCedula, string nombres = "JUAN PEREZ") =>
            RecorridoContratosService.DocumentoParaBuscar(new DocumentoPersona(ced, pas, esCedula, nombres));
        // Cédula (tipo true, o vacío): en PersonaCedula, con y sin el cero; la de 9 dígitos se completa; la de serie nueva vale.
        Assert.Equal(("1710034065", null, 'C', "cedula"), B("1710034065", null, true));
        Assert.Equal(("1710034065", null, 'C', "cedula"), B("1710034065", null, null));
        Assert.Equal(("0912345675", "912345675", 'C', "cedula"), B("912345675", null, true));
        Assert.Equal(("1760000008", null, 'C', "cedula"), B("1760000008", null, true));
        // Pasaporte (tipo false): en PersonaPasaporte, tal cual en mayúsculas, aunque la columna de la cédula tenga algo.
        Assert.Equal(("AB123456", null, 'P', "pasaporte"), B(null, " ab123456 ", false, "JOHN SMITH"));
        Assert.Equal(("AB123456", null, 'P', "pasaporte"), B("1710034065", "AB123456", false, "JOHN SMITH"));
        // El campo de su tipo vacío o de relleno: el otro (como Armonix salta «0000000000»).
        Assert.Equal(("AB123456", null, 'P', "pasaporte"), B("0000000000", "AB123456", true, "JOHN SMITH"));
        Assert.Equal(("1710034065", null, 'C', "cedula"), B("1710034065", "", false));
        // En la columna de la cédula pero no valida: se busca tal cual.
        Assert.Equal(("1710034066", null, 'C', "documento"), B("1710034066", null, true));
        // POR NACER (api-armonix ValidarPorNacer): la CI del titular + 1, 2 o 3; aunque traiga la del titular tal cual, no se busca.
        Assert.Equal((null, null, 'C', "por-nacer"), B(null, "17100340651", false, "POR NACER POR NACER"));
        Assert.Equal((null, null, 'C', "por-nacer"), B("1710034065", null, true, "POR NACER"));
        // Cédula + un dígito con el nombre del niño ya puesto, en la columna que esté: sigue siendo el número del titular.
        Assert.Equal((null, null, 'P', "derivado"), B(null, "17100340651", false, "LUIS PEREZ"));
        Assert.Equal((null, null, 'C', "derivado"), B("17100340651", null, true, "LUIS PEREZ"));
        // Vacío o de relleno.
        Assert.Equal((null, null, 'C', "sin-documento"), B("0000000000", "", true));
        Assert.Equal((null, null, 'P', "sin-documento"), B(null, "S/N", false));
        Assert.Equal((null, null, 'C', "sin-documento"), B(null, null, null));
    }

    [Fact]
    public void Un_contrato_con_dos_fichas_de_la_misma_persona_sale_una_vez()
    {
        // La misma persona dos veces en el mismo contrato (dos fichas): una sola fila, la de la ficha del caso; sin esto, el día
        // de la atención contaba como doble cobertura con un solo contrato.
        const int otra = 768598;
        var dos = new List<ContratoDePersona>
        {
            C("IND", 724016, "N5-D-C", "ELITE 5D", 1, "2015-01-12", "2027-05-12", 0, 1, Ella, 1, 1, "2015-01-12", null) with { Ficha = otra },
            C("IND", 724016, "N5-D-C", "ELITE 5D", 1, "2015-01-12", "2027-05-12", 0, 1, Ella, 1, 1, "2015-01-12", null) with { Ficha = Ella },
        };
        var r = RecorridoContratosService.Armar(dos, Ella, D("2026-10-20"), D("2026-09-01"));
        var f = Assert.Single(r.Filas);
        Assert.Equal(Ella, f.C.Ficha);
        Assert.False(f.OtraFicha);
        Assert.Equal(2, f.FichasEnElContrato);
        Assert.Single(r.Cubrian);
    }

    [Fact]
    public void Cuanto_estuvo_en_un_plan()
    {
        Assert.Equal("9 años y 1 mes", RecorridoContratosService.Duracion(D("2006-03-22"), D("2015-05-20")));
        Assert.Equal("8 meses", RecorridoContratosService.Duracion(D("2021-06-01"), D("2022-02-14")));
        Assert.Equal("1 año y 1 mes", RecorridoContratosService.Duracion(D("2020-08-27"), D("2021-09-27")));
        Assert.Equal("1 año", RecorridoContratosService.Duracion(D("2020-08-27"), D("2021-08-27")));
        Assert.Equal("menos de un mes", RecorridoContratosService.Duracion(D("2026-01-10"), D("2026-01-30")));
    }

    [Fact]
    public void Lo_que_pasa_con_cada_preexistencia_el_dia_de_la_atencion()
    {
        // NA-2848858: J30 es hallazgo (no se liquida, cubra o no); K80 se cubre desde un día después de la atención.
        var dia = D("2026-06-15");
        Assert.Equal(("no se liquida", "mal"), RecorridoContratosService.CoberturaPreexistencia(new PreexistenciaFicha { Codigo = "J30", Tipo = 3, CubreAmbDesde = "2020-01-01" }, dia, "el 15/06/2026"));
        Assert.Equal(("en carencia el 15/06/2026: se cubre desde el 16/06/2026", "aviso"),
            RecorridoContratosService.CoberturaPreexistencia(new PreexistenciaFicha { Codigo = "K80", Tipo = 1, CubreHospDesde = "2026-06-16" }, dia, "el 15/06/2026"));
        Assert.Equal(("se cubre desde el 01/01/2026", "ok"), RecorridoContratosService.CoberturaPreexistencia(new PreexistenciaFicha { Codigo = "E11", Tipo = 1, CubreAmbDesde = "2026-01-01" }, dia, "hoy"));
        Assert.Equal(("no se cubre", "mal"), RecorridoContratosService.CoberturaPreexistencia(new PreexistenciaFicha { Codigo = "I10", Tipo = 2, NoSeCubre = true }, dia, "hoy"));
    }

    // ── Otro contrato frente al del caso ──

    private static FichaAfiliado Ficha(string plan, decimal deducible, string? hospHasta, params string[] preex) => new()
    {
        CodigoPlanInterno = plan, NombrePlan = plan, DeducibleMonto = deducible, CarenciaHospHasta = hospHasta,
        PacientePreexistencias = preex.ToList()
    };

    [Fact]
    public void Lo_que_cambia_frente_al_contrato_del_caso()
    {
        var caso = Ficha("AF0570876298", 50, "2024-01-01", "E11");
        var otro = Ficha("OPTIMUS500-10K-PLUS", 120, "2026-11-16", "E11", "I10");
        var d = RecorridoContratosService.Diferencias(otro, caso, D("2026-08-28"));
        Assert.Contains(d, x => x.Contains("I10") && x.Contains("en el contrato del caso no está"));
        Assert.Contains(d, x => x.Contains("hospitalaria no estaba cumplida") && x.Contains("16/11/2026"));
        Assert.Contains(d, x => x.Contains("US$ 120,00"));
        Assert.Contains(d, x => x.StartsWith("Otro plan"));
    }

    [Fact]
    public void Las_preexistencias_del_detalle_tambien_cuentan()
    {
        // NA-2848858: la ficha guardada del caso solo trae el detalle (J30, K80, L20); el otro contrato no tiene ninguna.
        var caso = Ficha("STAR15LITE-70", 70, null);
        caso.Preexistencias = new() { new PreexistenciaFicha { Codigo = "J30" }, new PreexistenciaFicha { Codigo = "K80" }, new PreexistenciaFicha { Codigo = "L20" } };
        var otro = Ficha("75-MX-100-C", 10000, null);
        var d = RecorridoContratosService.Diferencias(otro, caso, D("2026-06-15"));
        Assert.Contains("En el contrato del caso tiene J30, K80 y L20 como preexistencia; aquí no.", d);
        Assert.Contains(d, x => x.Contains("US$ 10.000,00") && x.Contains("US$ 70,00"));
    }

    [Fact]
    public void Si_todo_es_igual_no_hay_diferencias()
    {
        var a = Ficha("ESEN-S", 120, "2020-01-01", "E11");
        var b = Ficha("ESEN-S", 120, "2020-01-01", "E11");
        Assert.Empty(RecorridoContratosService.Diferencias(a, b, D("2026-08-28")));
    }
}
