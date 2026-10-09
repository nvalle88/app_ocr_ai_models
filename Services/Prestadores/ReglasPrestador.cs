using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace app_ocr_ai_models.Services.Prestadores;

/// <summary>
/// Qué se concluye de lo que dijo cada fuente sobre un prestador. Funciones puras: lo consultado
/// entra ya leído y sale el resumen por fuente, las alertas y el color. Medido el 6-oct-2026:
/// 966 de 1.316 convenios activos tienen FechaPermisoFin vencida en nuestra base — ese dato no se
/// mantiene, así que se muestra pero NO es alerta.
/// </summary>
public static class ReglasPrestador
{
    private static readonly string[] PalabrasSalud =
    {
        "medic", "salud", "hospital", "clinic", "odont", "farmac", "laborator", "diagnost", "terap", "psicol", "fisioterap",
        "enfermer", "optic", "oftalm", "radiolog", "imagen", "ambulanc", "sanator", "nutric", "rehabilit", "quirurg", "dental",
        "obstet", "pediatr", "dermat", "cardiol", "traumat", "oncol", "dialisis", "optometr", "veterin",
    };

    public static void Evaluar(PrestadorVerificado p, SriContribuyente? sri, List<SriEstablecimiento>? establecimientos,
                               ConveniosNuestros? nuestra, ArcsaConsulta? arcsa, AcessProfesional? acess, DateTime hoy,
                               RedDelPlan? red = null)
    {
        p.Alertas.Clear();
        // ── SRI ──
        if (sri != null)
        {
            var f = Fuente(p, FuentesPrestador.Sri);
            var partes = new List<string>();
            var activo = string.Equals(sri.Estado, "ACTIVO", StringComparison.OrdinalIgnoreCase);
            partes.Add((activo ? "RUC activo" : "RUC " + (sri.Estado ?? "sin estado").ToUpperInvariant())
                       + (!string.IsNullOrWhiteSpace(sri.FechaInicio) ? " desde el " + Fecha(sri.FechaInicio) : ""));
            if (!activo) Alerta(p, FuentesPrestador.Sri, "bad", $"RUC {(sri.Estado ?? "sin estado").ToLowerInvariant()} en el SRI{(sri.MotivoCancelacion != null ? " (" + sri.MotivoCancelacion.ToLowerInvariant() + ")" : "")}");
            if (!string.IsNullOrWhiteSpace(sri.FechaCese) && string.IsNullOrWhiteSpace(sri.FechaReinicio))
                Alerta(p, FuentesPrestador.Sri, "bad", $"cesó actividades el {Fecha(sri.FechaCese)}");
            if (sri.Fantasma) Alerta(p, FuentesPrestador.Sri, "bad", "el SRI lo marca como CONTRIBUYENTE FANTASMA");
            if (sri.TransaccionesInexistentes) Alerta(p, FuentesPrestador.Sri, "bad", "el SRI lo marca con TRANSACCIONES INEXISTENTES");
            if (!string.IsNullOrWhiteSpace(sri.ActividadPrincipal))
            {
                var act = Resumir(sri.ActividadPrincipal, 90);
                partes.Add("actividad: " + act.ToLowerInvariant());
                if (!EsActividadDeSalud(sri.ActividadPrincipal))
                    Alerta(p, FuentesPrestador.Sri, "warn", $"su actividad en el SRI no es de salud: «{act}»");
            }
            // Solo con el nombre que trae la factura: si llegó solo por OCR, el nombre a la vista salió de nuestra base.
            if (!string.IsNullOrWhiteSpace(sri.RazonSocial) && !string.IsNullOrWhiteSpace(p.NombreFactura) && Parecido(sri.RazonSocial, p.NombreFactura) < 0.4)
                Alerta(p, FuentesPrestador.Sri, "warn", $"la factura dice «{p.NombreFactura}» y el SRI «{sri.RazonSocial}»", deLaFactura: true);
            f.Resumen = string.Join(" · ", partes);
            f.Tono = TonoDe(p, FuentesPrestador.Sri);
        }
        if (establecimientos != null)
        {
            var f = Fuente(p, FuentesPrestador.SriEstablecimientos);
            var abiertos = establecimientos.Count(e => string.Equals(e.Estado, "ABIERTO", StringComparison.OrdinalIgnoreCase));
            var partes = new List<string>();
            foreach (var est in p.Establecimientos)
            {
                var e = establecimientos.FirstOrDefault(x => LectorGobierno.NormalizarEstablecimiento(x.Numero) == LectorGobierno.NormalizarEstablecimiento(est));
                if (e == null) { partes.Add($"el establecimiento {est} de la factura no consta"); Alerta(p, FuentesPrestador.SriEstablecimientos, "warn", $"el establecimiento {est} de la factura no consta en el SRI", est); continue; }
                var abierto = string.Equals(e.Estado, "ABIERTO", StringComparison.OrdinalIgnoreCase);
                var nombre = e.NombreComercial != null ? ": " + Nombre(Resumir(e.NombreComercial, 45)) : "";
                partes.Add($"el establecimiento {est} de la factura está {(abierto ? "abierto" : (e.Estado ?? "sin estado").ToLowerInvariant())}{nombre}");
                if (!abierto) Alerta(p, FuentesPrestador.SriEstablecimientos, "bad", $"el establecimiento {est} de la factura está {(e.Estado ?? "sin estado").ToUpperInvariant()} en el SRI{(e.NombreComercial != null ? " (" + Nombre(Resumir(e.NombreComercial, 45)) + ")" : "")}", est);
            }
            partes.Add($"{abiertos} abierto{(abiertos == 1 ? "" : "s")} de {establecimientos.Count} en total");
            f.Resumen = string.Join(" · ", partes);
            f.Tono = TonoDe(p, FuentesPrestador.SriEstablecimientos);
        }
        // ── Nuestra base ── (un RUC puede tener varios convenios: se nombran TODOS, por su nombre y su tipo)
        if (nuestra != null)
        {
            var f = Fuente(p, FuentesPrestador.Nuestra);
            var activos = nuestra.Convenios.Where(c => c.Estado == 1).ToList();
            if (nuestra.Convenios.Count == 0) { f.Resumen = $"RUC {p.Ruc} sin convenio con Salud (red abierta)"; f.Tono = "muted"; }
            else if (activos.Count == 0)
            {
                var estados = nuestra.Convenios.Select(c => c.EstadoNombre ?? c.Estado?.ToString()).Where(e => !string.IsNullOrWhiteSpace(e)).Distinct().ToList();
                f.Resumen = $"RUC {p.Ruc} sin convenio activo" + (estados.Count > 0 ? " (registrado como " + string.Join(" y ", estados.Select(e => "«" + e + "»")) + ")" : "");
                f.Tono = "muted";
            }
            else
            {
                var partes = new List<string> { $"RUC {p.Ruc} en convenio como " + ListaDeConvenios(activos.Select(c => (NombreDe(c.NombreComercial, c.NombrePrestador), c.TipoPrestador))) };
                if (activos.Count == 1 && !string.IsNullOrWhiteSpace(activos[0].FechaPermisoFin)) partes.Add("fecha de permiso anotada en el convenio: " + Fecha(activos[0].FechaPermisoFin));
                f.Resumen = string.Join(" · ", partes);
                f.Tono = "ok";
            }
        }
        // ── ARCSA (farmacias y lo que vigila ARCSA) ──
        if (arcsa != null)
        {
            var f = Fuente(p, FuentesPrestador.Arcsa);
            if (arcsa.Total == 0) { f.Resumen = "no tiene permisos en ARCSA (no es farmacia ni otro establecimiento que vigile ARCSA, o no consta)"; f.Tono = "muted"; }
            else
            {
                var partes = new List<string>();
                foreach (var est in p.Establecimientos)
                {
                    var per = arcsa.Permisos.FirstOrDefault(x => LectorGobierno.NormalizarEstablecimiento(x.Establecimiento) == LectorGobierno.NormalizarEstablecimiento(est));
                    if (per == null) { partes.Add($"el establecimiento {est} de la factura no tiene permiso registrado"); Alerta(p, FuentesPrestador.Arcsa, "warn", $"el establecimiento {est} de la factura no tiene permiso en ARCSA", est); continue; }
                    var vig = per.FechaVigencia != null ? Fecha(per.FechaVigencia) : null;
                    var caducado = per.Caducado == true || (per.FechaVigencia != null && string.CompareOrdinal(per.FechaVigencia, hoy.ToString("yyyy-MM-dd")) < 0);
                    var tipo = per.TipoEstablecimiento != null ? " (" + Singular(per.TipoEstablecimiento.ToLowerInvariant()) + ")" : "";
                    partes.Add(caducado
                        ? $"el permiso del establecimiento {est} de la factura está CADUCADO{(vig != null ? ": venció el " + vig : "")}{tipo}"
                        : $"el permiso del establecimiento {est} de la factura está vigente{(vig != null ? " hasta el " + vig : "")}{tipo}");
                    if (caducado) Alerta(p, FuentesPrestador.Arcsa, "bad", $"permiso ARCSA del establecimiento {est} CADUCADO{(vig != null ? " (venció el " + vig + ")" : "")}", est);
                }
                partes.Add($"{arcsa.Total} permiso{(arcsa.Total == 1 ? "" : "s")} en total");
                f.Resumen = string.Join(" · ", partes);
                f.Tono = TonoDe(p, FuentesPrestador.Arcsa);
            }
        }
        // ── ACESS (títulos del profesional) ──
        if (acess != null)
        {
            var f = Fuente(p, FuentesPrestador.Acess);
            if (acess.Titulos.Count == 0)
            {
                f.Resumen = "sin títulos registrados en ACESS";
                f.Tono = "warn";
                Alerta(p, FuentesPrestador.Acess, "warn", "no tiene títulos registrados en ACESS");
            }
            else
            {
                var profesiones = acess.Titulos.Select(t => t.Profesion ?? t.Titulo).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
                f.Resumen = (acess.Nombres != null ? Nombre(acess.Nombres) + " · " : "") + "títulos registrados: " + string.Join(", ", profesiones.Select(x => x!.ToLowerInvariant()));
                f.Tono = "ok";
                var esp = p.MedicoEspecialidad;
                if (!string.IsNullOrWhiteSpace(esp) && !EsGeneral(esp) && !acess.Titulos.Any(t => Parecido(esp, (t.Profesion ?? "") + " " + (t.Titulo ?? "")) >= 0.5))
                {
                    Alerta(p, FuentesPrestador.Acess, "warn", $"la factura dice «{esp}» y esa especialidad no consta entre sus títulos registrados ({string.Join(", ", profesiones.Select(x => x!.ToLowerInvariant()))})", deLaFactura: true);
                    f.Tono = "warn";
                }
                if (!string.IsNullOrWhiteSpace(acess.Nombres) && !string.IsNullOrWhiteSpace(p.NombreFactura) && p.PersonaNatural && Parecido(acess.Nombres, p.NombreFactura) < 0.4)
                { Alerta(p, FuentesPrestador.Acess, "warn", $"la factura dice «{p.NombreFactura}» y ACESS «{acess.Nombres}»", deLaFactura: true); f.Tono = "warn"; }
            }
        }
        // ── Red del plan (con el plan, la versión y el nivel del contrato del caso) ──
        if (red != null) EvaluarRed(p, red, nuestra);
        p.Tono = p.Fuentes.Count == 0 ? "sin"
               : p.Alertas.Any(a => a.Tono == "bad") ? "bad"
               : p.Alertas.Any(a => a.Tono == "warn") ? "warn"
               : p.Fuentes.All(x => x.Tono == "sin") ? "sin" : "ok";
    }

    /// <summary>
    /// La red del plan. Planes nuevos (red propia): fuera de la red va el porcentaje SIN convenio, aunque tenga convenio.
    /// Tradicionales: cuenta el nivel (regla EncontrarNivel de Armonix). La red preferencial de los corporativos no
    /// cambia el porcentaje. Estar fuera de la red es un AVISO: cambia lo que se paga, no dice nada de fraude.
    /// Si el RUC tiene varios convenios se dice el resultado de CADA UNO, con su nombre y su tipo; el aviso sale solo si
    /// ninguno está en la red ni es de su nivel.
    /// </summary>
    private static void EvaluarRed(PrestadorVerificado p, RedDelPlan red, ConveniosNuestros? nuestra = null)
    {
        var f = Fuente(p, FuentesPrestador.Red);
        var plan = red.Plan ?? "su plan";
        // La evidencia: las redes del plan y las del convenio, como están en Armonix. Sin ellas, el texto de antes.
        var redesPlan = red.RedesDelPlan.Count > 0 ? $"; el plan {plan} usa {(red.RedesDelPlan.Count == 1 ? "la red" : "las redes")} {Lista(red.RedesDelPlan)}" : "";
        // Nombre y tipo de cada convenio: los de nuestra base (traen el nombre comercial); si no, los de la consulta.
        string Nm(RedConvenio x)
        {
            var n = nuestra?.Convenios.FirstOrDefault(c => c.NumeroConvenio == x.NumeroConvenio);
            return "«" + NombreDe(n?.NombreComercial ?? x.Prestador, n?.NombrePrestador ?? x.Prestador) + "»";
        }
        string Tp(RedConvenio x)
        {
            var t = nuestra?.Convenios.FirstOrDefault(c => c.NumeroConvenio == x.NumeroConvenio)?.TipoPrestador ?? x.TipoPrestador;
            return string.IsNullOrWhiteSpace(t) ? "" : " (" + t.Trim().ToLowerInvariant() + ")";
        }
        if (red.Convenios.Count == 0)
        {
            if (red.Modelo == 1)
            {
                f.Resumen = redesPlan.Length > 0 ? $"fuera de su red: no tiene convenio con Salud{redesPlan}"
                                                 : $"no está en la red del plan {plan}: no tiene convenio con Salud";
                Alerta(p, FuentesPrestador.Red, "warn", $"fuera de la red del plan {plan}: va con el porcentaje SIN convenio, que en algunos planes es cero");
                f.Tono = "warn";
            }
            else { f.Resumen = $"no tiene convenio con Salud: en el plan {plan} va con el porcentaje SIN convenio"; f.Tono = "muted"; }
            return;
        }
        if (red.Convenios.Count > 1) { EvaluarRedVarios(p, f, red, plan, redesPlan, x => Nm(x) + Tp(x)); return; }

        var c = red.Convenios[0];
        var enConvenio = c.Convenio == "EN CONVENIO";
        // Por su nombre; si no está en convenio, con su estado: «García Velásquez María Eloísa» (sin convenio).
        var quien = enConvenio ? Nm(c) : $"{Nm(c)} ({(c.Convenio ?? "sin convenio").ToLowerInvariant()})";
        var niveles = $"el prestador es de nivel {c.NivelDesde} a {c.NivelHasta} y el contrato de nivel {red.Nivel}";
        var nivelesDe = $"{Nm(c)} es de nivel {c.NivelDesde} a {c.NivelHasta} y el contrato de nivel {red.Nivel}";
        switch (c.SuRed)
        {
            case "EN SU RED":
                if (redesPlan.Length > 0 && c.Redes.Count > 0)
                {
                    var comunes = c.Redes.Where(x => red.RedesDelPlan.Contains(x, StringComparer.OrdinalIgnoreCase)).ToList();
                    var otras = c.Redes.Count - comunes.Count;
                    f.Resumen = $"en su red: en Armonix {quien} está en {Lista(comunes)}{(otras > 0 ? $" (y en {otras} red{(otras == 1 ? "" : "es")} más)" : "")}, "
                              + $"{(comunes.Count == 1 ? "red" : "redes")} del plan {plan}: va con el porcentaje CON convenio";
                }
                else f.Resumen = $"en la red del plan {plan} ({quien}): va con el porcentaje CON convenio";
                f.Tono = "ok";
                break;
            case "FUERA DE SU RED":
                f.Resumen = redesPlan.Length == 0 ? $"fuera de la red del plan {plan} ({quien})"
                          : $"fuera de su red: en Armonix {quien} {(c.Redes.Count > 0 ? "está en " + Lista(c.Redes) : "no está en ninguna red")}{redesPlan}";
                Alerta(p, FuentesPrestador.Red, "warn", $"fuera de la red del plan {plan}: va con el porcentaje SIN convenio, que en algunos planes es cero"
                                                        + (enConvenio ? ". Tiene convenio con Salud, pero en este plan cuenta la red" : ""));
                f.Tono = "warn";
                break;
            case "EN SU RED PREFERENCIAL":
            case "FUERA DE SU RED PREFERENCIAL":
                f.Resumen = $"{quien} {(c.SuRed.StartsWith("EN ") ? "está en" : "está fuera de")} la red preferencial del plan {plan}; el porcentaje lo decide el convenio";
                f.Tono = enConvenio ? "ok" : "muted";
                break;
            case "DE SU NIVEL":
                f.Resumen = $"en convenio y de su nivel: {nivelesDe}; va con el porcentaje CON convenio"; f.Tono = "ok";
                break;
            case "NIVEL SUPERIOR AL DE SU PLAN":
                f.Resumen = $"de un nivel superior al de su plan: {nivelesDe}";
                Alerta(p, FuentesPrestador.Red, "warn", $"{niveles}: el plan reconoce los valores de su nivel, y en una hospitalización el porcentaje baja por cada nivel de diferencia ({c.NivelDesde - red.Nivel})");
                f.Tono = "warn";
                break;
            default:
                // Plan sin red propia y sin nivel que mirar (corporativo, centro médico o contrato sin nivel): decide el convenio.
                f.Resumen = enConvenio
                    ? $"en convenio con Salud como {quien}; el plan {plan} no tiene red propia: va con el porcentaje CON convenio"
                      + (red.Nivel == null && red.Producto != "COR" ? " (sin el nivel del contrato no se miró el nivel)" : "")
                    : $"{quien}; el plan {plan} no tiene red propia: va con el porcentaje SIN convenio";
                f.Tono = enConvenio ? "ok" : "muted";
                break;
        }
    }

    /// <summary>
    /// Un RUC con varios convenios (Arboleda: el hospital y el centro médico): el resultado de cada uno, con su nombre y su
    /// tipo. Va CON convenio si alguno está en la red, es de su nivel o está en convenio en un plan sin red propia; el
    /// aviso, solo si ninguno.
    /// </summary>
    private static void EvaluarRedVarios(PrestadorVerificado p, FuenteVerificada f, RedDelPlan red, string plan, string redesPlan, Func<RedConvenio, string> etiqueta)
    {
        bool EnConvenio(RedConvenio c) => c.Convenio == "EN CONVENIO";
        string Resultado(RedConvenio c) => c.SuRed switch
        {
            "EN SU RED" => "en su red" + (c.Redes.Count > 0 ? " (está en " + Lista(c.Redes.Where(x => red.RedesDelPlan.Contains(x, StringComparer.OrdinalIgnoreCase)).ToList()) + ")" : ""),
            "FUERA DE SU RED" => "fuera de su red" + (c.Redes.Count > 0 ? " (está en " + Lista(c.Redes) + ")" : " (no está en ninguna red)"),
            "EN SU RED PREFERENCIAL" => "en la red preferencial",
            "FUERA DE SU RED PREFERENCIAL" => "fuera de la red preferencial",
            "DE SU NIVEL" => $"de su nivel (nivel {c.NivelDesde} a {c.NivelHasta})",
            "NIVEL SUPERIOR AL DE SU PLAN" => $"de un nivel superior (nivel {c.NivelDesde} a {c.NivelHasta})",
            _ => EnConvenio(c) ? "en convenio" : (c.Convenio ?? "sin convenio").ToLowerInvariant(),
        };
        bool Bueno(RedConvenio c) => c.SuRed is "EN SU RED" or "EN SU RED PREFERENCIAL" or "DE SU NIVEL"
                                     || (c.SuRed is null or "FUERA DE SU RED PREFERENCIAL" && EnConvenio(c));
        var conNivel = red.Convenios.Any(c => c.SuRed is "DE SU NIVEL" or "NIVEL SUPERIOR AL DE SU PLAN");
        var cola = redesPlan.Length > 0 ? redesPlan
                 : conNivel && red.Nivel != null ? $"; el contrato es de nivel {red.Nivel}"
                 : red.Modelo == 0 ? $"; el plan {plan} no tiene red propia" : "";
        f.Resumen = string.Join(" · ", red.Convenios.Select(c => $"{etiqueta(c)}: {Resultado(c)}")) + cola;

        if (red.Convenios.Any(Bueno)) { f.Tono = "ok"; return; }
        if (red.Convenios.Any(c => c.SuRed == "FUERA DE SU RED"))
        {
            Alerta(p, FuentesPrestador.Red, "warn", $"ninguno de sus convenios está en la red del plan {plan}: va con el porcentaje SIN convenio, que en algunos planes es cero");
            f.Tono = "warn";
            return;
        }
        var sup = red.Convenios.Where(c => c.SuRed == "NIVEL SUPERIOR AL DE SU PLAN").OrderBy(c => c.NivelDesde).FirstOrDefault();
        if (sup != null)
        {
            Alerta(p, FuentesPrestador.Red, "warn", $"el prestador es de nivel {sup.NivelDesde} a {sup.NivelHasta} y el contrato de nivel {red.Nivel}: el plan reconoce los valores de su nivel, y en una hospitalización el porcentaje baja por cada nivel de diferencia ({sup.NivelDesde - red.Nivel})");
            f.Tono = "warn";
            return;
        }
        f.Tono = "muted";
    }

    /// <summary>El nombre para mostrar: el comercial, o el del prestador si no hay; con mayúsculas de nombre propio.</summary>
    private static string NombreDe(string? comercial, string? prestador)
    {
        var n = !string.IsNullOrWhiteSpace(comercial) ? comercial : prestador;
        return string.IsNullOrWhiteSpace(n) ? "el prestador" : Nombre(n.Trim());
    }

    /// <summary>
    /// Los convenios de un RUC en una línea: con nombres distintos, «A» (tipo), «B» (tipo); con el mismo nombre, uno solo
    /// con los dos tipos: «Hospital del Río» (clínica/hospital y centro de médicos).
    /// </summary>
    public static string ListaDeConvenios(IEnumerable<(string Nombre, string? Tipo)> convenios) =>
        string.Join(", ", convenios.GroupBy(c => c.Nombre, StringComparer.OrdinalIgnoreCase).Select(g =>
        {
            var tipos = g.Select(c => c.Tipo?.Trim().ToLowerInvariant()).Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().ToList();
            return "«" + g.First().Nombre + "»" + (tipos.Count > 0 ? " (" + string.Join(" y ", tipos) + ")" : "");
        }));

    /// <summary>«SKY» · «SKY y STAR» · «PRO, SKY y STAR» (hasta 6; el resto se cuenta).</summary>
    private static string Lista(IReadOnlyList<string> xs)
    {
        if (xs.Count == 0) return "ninguna";
        var ver = xs.Take(6).ToList();
        var resto = xs.Count - ver.Count;
        var texto = ver.Count == 1 ? ver[0] : string.Join(", ", ver.Take(ver.Count - 1)) + " y " + ver[^1];
        return resto > 0 ? $"{string.Join(", ", ver)} y {resto} más" : texto;
    }

    /// <summary>
    /// Lee la respuesta de la tool buscar_prestador_convenio ({rowCount, rows}) para un RUC. El «modelo» de red sale de la
    /// primera fila (ComoSeBusco); sin filas, el que se pasa (se consulta aparte, porque sin filas la tool no lo dice).
    /// </summary>
    public static RedDelPlan LeerRed(string json, PlanDelCaso plan, int? nivel, int? modeloSinFilas)
    {
        var red = new RedDelPlan { Plan = plan.Nombre, Nivel = nivel, Producto = plan.Producto };
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("error", out var err))
            throw new InvalidOperationException("La consulta de la red respondió con error: " + (doc.RootElement.TryGetProperty("message", out var m) ? m.GetString() : err.ToString()));
        foreach (var fila in doc.RootElement.GetProperty("rows").EnumerateArray())
        {
            var numero = Entero(fila, "NumeroConvenio");
            if (numero == null) continue;
            red.Convenios.Add(new RedConvenio
            {
                NumeroConvenio = numero.Value, Prestador = Texto(fila, "Prestador"), TipoPrestador = Texto(fila, "TipoPrestador"),
                Convenio = Texto(fila, "Convenio"), SuRed = Texto(fila, "SuRed"),
                NivelDesde = Entero(fila, "NivelDesde"), NivelHasta = Entero(fila, "NivelHasta"),
            });
            if (red.Convenios.Count == 1)
            {
                var como = Texto(fila, "ComoSeBusco") ?? "";
                red.Modelo = como.Contains("no tiene red propia") ? 0 : como.Contains("tiene red propia") ? 1 : como.Contains("red preferencial") ? 2 : null;
            }
        }
        if (red.Convenios.Count == 0) red.Modelo = modeloSinFilas;
        return red;

        static string? Texto(System.Text.Json.JsonElement e, string campo) =>
            e.TryGetProperty(campo, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString()?.Trim() : null;
        static int? Entero(System.Text.Json.JsonElement e, string campo)
        {
            if (!e.TryGetProperty(campo, out var v)) return null;
            if (v.ValueKind == System.Text.Json.JsonValueKind.Number) return v.TryGetInt32(out var i) ? i : (int)v.GetDecimal();
            return v.ValueKind == System.Text.Json.JsonValueKind.String && int.TryParse(v.GetString(), out var s) ? s : null;
        }
    }

    /// <summary>Lo que recibe el modelo: por prestador, lo que dijo cada fuente y las alertas. Null si no hay nada.</summary>
    public static string? TextoParaModelo(IReadOnlyList<PrestadorVerificado>? lista)
    {
        if (lista == null || lista.Count == 0) return null;
        var sb = new StringBuilder();
        sb.AppendLine(lista.Any(p => p.Fuentes.Any(f => f.Fuente == FuentesPrestador.Red))
            ? "## Prestadores que facturaron (verificados contra el SRI, nuestra base, ARCSA, ACESS y la red del plan)"
            : "## Prestadores que facturaron (verificados contra el SRI, nuestra base, ARCSA y ACESS)");
        void Fuentes(PrestadorVerificado p)
        {
            foreach (var f in p.Fuentes)
                sb.AppendLine($"  · {f.Nombre}{(f.ConsultadoEn != null ? " (consultado el " + f.ConsultadoEn.Value.ToString("dd/MM/yyyy") + ")" : "")}: {f.Resumen}{(f.Desactualizada ? " [no se pudo actualizar hoy]" : "")}");
            foreach (var a in p.Alertas)
                sb.AppendLine($"  · {(a.Tono == "bad" ? "ALERTA" : "AVISO")} ({FuentesPrestador.Nombre(a.Fuente)}): {a.Texto}");
            if (p.Fuentes.Count == 0) sb.AppendLine("  · No se pudo verificar en ninguna fuente.");
        }
        foreach (var p in lista.Where(p => !p.SinFactura))
        {
            sb.AppendLine($"- {p.Nombre ?? "(sin nombre)"} · RUC {p.Ruc}{(p.Tipo != null ? " · " + p.Tipo.ToLowerInvariant() : "")} · facturas {string.Join(", ", p.Facturas)}");
            Fuentes(p);
        }
        var atendieron = lista.Where(p => p.SinFactura).ToList();
        if (atendieron.Count > 0)
        {
            sb.AppendLine("## Prestadores que atendieron sin facturar en este sobre (aparecen en el membrete de sus hojas; verificados por el RUC de su convenio)");
            foreach (var p in atendieron)
            {
                sb.AppendLine($"- {p.Nombre ?? "(sin nombre)"} · RUC {p.Ruc} · aparece en: {DetectorAtendieron.DondeAparece(p.Apariciones)}");
                Fuentes(p);
            }
            sb.AppendLine("Estos no facturaron en el sobre: dicen dónde se atendió el paciente (laboratorio, receta, epicrisis…). No son facturas ni se pagan por ellos.");
        }
        sb.AppendLine("Una ALERTA de un prestador (RUC inactivo o fantasma, establecimiento cerrado, permiso caducado) va en alertasFraude citando la fuente y la fecha de consulta. Un AVISO se menciona; no decide por sí solo.");
        if (lista.Any(p => p.Fuentes.Any(f => f.Fuente == FuentesPrestador.Red)))
            sb.AppendLine("La «Red del plan» ya está resuelta con el plan, la versión y el nivel del contrato (la misma regla de buscar_prestador_convenio): dice si va el porcentaje CON o SIN convenio. Estar fuera de la red o ser de un nivel superior cambia el porcentaje; no es fraude.");
        return sb.ToString().TrimEnd();
    }

    public static bool EsActividadDeSalud(string? actividad)
    {
        var n = Normal(actividad);
        return PalabrasSalud.Any(n.Contains);
    }

    /// <summary>Qué parte de las palabras del texto corto aparece en el largo (sin tildes ni mayúsculas).</summary>
    public static double Parecido(string? a, string? b)
    {
        var pa = Palabras(a); var pb = Palabras(b);
        if (pa.Count == 0 || pb.Count == 0) return 0;
        var corto = pa.Count <= pb.Count ? pa : pb; var largo = ReferenceEquals(corto, pa) ? pb : pa;
        return (double)corto.Count(largo.Contains) / corto.Count;
    }

    private static bool EsGeneral(string esp)
    {
        var n = Normal(esp);
        return n.Contains("general") || n == "medico" || n == "medica" || n == "medicina";
    }

    private static FuenteVerificada Fuente(PrestadorVerificado p, string fuente)
    {
        var f = p.Fuentes.FirstOrDefault(x => x.Fuente == fuente);
        if (f == null) { f = new FuenteVerificada { Fuente = fuente }; p.Fuentes.Add(f); }
        return f;
    }

    private static void Alerta(PrestadorVerificado p, string fuente, string tono, string texto, string? establecimiento = null, bool deLaFactura = false) =>
        p.Alertas.Add(new AlertaPrestador { Fuente = fuente, Tono = tono, Texto = texto, Establecimiento = establecimiento, DeLaFactura = deLaFactura });

    private static string TonoDe(PrestadorVerificado p, string fuente) =>
        p.Alertas.Any(a => a.Fuente == fuente && a.Tono == "bad") ? "bad"
        : p.Alertas.Any(a => a.Fuente == fuente) ? "warn" : "ok";

    public static string Fecha(string? yyyyMMdd) =>
        DateTime.TryParseExact(yyyyMMdd, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.ToString("dd/MM/yyyy") : (yyyyMMdd ?? "—");

    /// <summary>Recorta en una palabra entera, no a mitad de una.</summary>
    private static string Resumir(string s, int largo)
    {
        if (s.Length <= largo) return s;
        var corte = s.LastIndexOf(' ', largo);
        return s[..(corte > largo / 2 ? corte : largo)].TrimEnd(' ', ',', ';') + "…";
    }

    private static string Singular(string s) =>
        s.StartsWith("establecimientos ") ? "establecimiento " + Regex.Replace(s["establecimientos ".Length..], @"(ic|iv)os$", "$1o") : s;

    /// <summary>«HOSPITAL VOZANDES QUITO HVQ S A» → «Hospital Vozandes Quito HVQ S A»: las siglas (con punto o sin vocales) quedan
    /// y los conectores van en minúscula.</summary>
    public static string Nombre(string s)
    {
        if (string.IsNullOrWhiteSpace(s) || s.Any(char.IsLower)) return s.Trim();
        var ec = CultureInfo.GetCultureInfo("es-EC");
        var palabras = s.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" ", palabras.Select((w, i) =>
            w.Contains('.') && w.Length <= 6 ? w
            : w.StartsWith('(') && w.EndsWith(')') && w.Length <= 7 ? w            // «(IEP)»: sigla entre paréntesis
            : i > 0 && Conectores.Contains(w) ? w.ToLower(ec)
            : !w.Any(c => "AEIOUÁÉÍÓÚ".Contains(c)) ? w
            : ec.TextInfo.ToTitleCase(w.ToLower(ec))));
    }

    private static readonly HashSet<string> Conectores = new(StringComparer.Ordinal) { "DE", "DEL", "LA", "LAS", "LOS", "Y", "E", "EN" };

    private static readonly HashSet<string> Vacias = new(StringComparer.Ordinal)
    { "de", "la", "el", "los", "las", "del", "y", "e", "en", "sa", "s", "a", "cia", "ltda", "c", "l", "dr", "dra", "md" };

    private static HashSet<string> Palabras(string? t) =>
        Normal(t).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(p => p.Length >= 3 && !Vacias.Contains(p)).ToHashSet(StringComparer.Ordinal);

    private static string Normal(string? t)
    {
        if (string.IsNullOrWhiteSpace(t)) return "";
        var d = t.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : ' ');
        }
        return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }
}
