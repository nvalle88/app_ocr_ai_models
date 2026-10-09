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
            if (!string.IsNullOrWhiteSpace(sri.RazonSocial) && !string.IsNullOrWhiteSpace(p.Nombre) && Parecido(sri.RazonSocial, p.Nombre) < 0.4)
                Alerta(p, FuentesPrestador.Sri, "warn", $"la factura dice «{p.Nombre}» y el SRI «{sri.RazonSocial}»", deLaFactura: true);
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
        // Un RUC puede tener varios convenios: nuestra base y la red hablan del MISMO, el de la factura. En el texto cada
        // convenio va por su NOMBRE (el comercial), no por su número interno, que al auditor no le dice nada.
        var elegido = ConvenioDeLaFactura(p.Nombre, nuestra, red);
        var nombres = NombresDeConvenios(nuestra, red);
        string Nm(int numero) => nombres.TryGetValue(numero, out var n) ? n : "el prestador";
        // ── Nuestra base ──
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
                var c = activos.FirstOrDefault(x => x.NumeroConvenio == elegido?.Numero) ?? activos[0];
                string Tipo(ConvenioNuestro x) => string.IsNullOrWhiteSpace(x.TipoPrestador) ? "" : " (" + x.TipoPrestador.Trim().ToLowerInvariant() + ")";
                var otros = activos.Where(x => x != c).ToList();
                var partes = new List<string> { $"RUC {p.Ruc} en convenio como {Nm(c.NumeroConvenio)}{Tipo(c)}{(otros.Count > 0 && elegido?.PorNombre == true ? ", el de la factura" : "")}" };
                if (!string.IsNullOrWhiteSpace(c.FechaPermisoFin)) partes.Add("fecha de permiso anotada en el convenio: " + Fecha(c.FechaPermisoFin));
                if (otros.Count > 0)
                    partes.Add("con el mismo RUC también: " + string.Join(", ", otros.Take(3).Select(x => Nm(x.NumeroConvenio) + Tipo(x)))
                               + (otros.Count > 3 ? $" y {otros.Count - 3} más" : ""));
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
                if (!string.IsNullOrWhiteSpace(acess.Nombres) && !string.IsNullOrWhiteSpace(p.Nombre) && p.PersonaNatural && Parecido(acess.Nombres, p.Nombre) < 0.4)
                { Alerta(p, FuentesPrestador.Acess, "warn", $"la factura dice «{p.Nombre}» y ACESS «{acess.Nombres}»", deLaFactura: true); f.Tono = "warn"; }
            }
        }
        // ── Red del plan (con el plan, la versión y el nivel del contrato del caso) ──
        if (red != null) EvaluarRed(p, red, elegido?.Numero, nombres);
        p.Tono = p.Fuentes.Count == 0 ? "sin"
               : p.Alertas.Any(a => a.Tono == "bad") ? "bad"
               : p.Alertas.Any(a => a.Tono == "warn") ? "warn"
               : p.Fuentes.All(x => x.Tono == "sin") ? "sin" : "ok";
    }

    /// <summary>
    /// La red del plan. Planes nuevos (red propia): fuera de la red va el porcentaje SIN convenio, aunque tenga convenio.
    /// Tradicionales: cuenta el nivel (regla EncontrarNivel de Armonix). La red preferencial de los corporativos no
    /// cambia el porcentaje. Estar fuera de la red es un AVISO: cambia lo que se paga, no dice nada de fraude.
    /// </summary>
    /// <summary>
    /// De los convenios de un RUC, el de la FACTURA. Un mismo RUC puede tener varios —Arboleda: 5097608 «Hospital General
    /// Arboleda» (clínica) y 69929 «Centro de Especialidades Arboleda» (centro médico)— y nuestra base y la red tomaban cada
    /// una el suyo (8-oct-2026). Gana el activo cuyo nombre se parece al que trae la factura, si el nombre los distingue;
    /// si no, el que prefiere la consulta de la red (el que está en la red, luego el activo); si no hay red, el activo de
    /// número más alto, como antes. Null si el RUC no tiene convenios.
    /// </summary>
    public static (int Numero, bool PorNombre)? ConvenioDeLaFactura(string? nombreFactura, ConveniosNuestros? nuestra, RedDelPlan? red)
    {
        // Candidatos: los de nuestra base (traen el nombre comercial); sin ella, los de la red.
        var candidatos = nuestra?.Convenios is { Count: > 0 } lista
            ? lista.Select(c => (c.NumeroConvenio, Activo: c.Estado == 1, Nombres: new[] { c.NombreComercial, c.NombrePrestador })).ToList()
            : (red?.Convenios ?? new()).Select(c => (c.NumeroConvenio, Activo: c.Convenio == "EN CONVENIO", Nombres: new[] { c.Prestador })).ToList();
        if (candidatos.Count == 0) return null;
        var pool = candidatos.Any(c => c.Activo) ? candidatos.Where(c => c.Activo).ToList() : candidatos;
        if (pool.Count == 1) return (pool[0].NumeroConvenio, false);

        if (!string.IsNullOrWhiteSpace(nombreFactura))
        {
            var porParecido = pool.Select(c => (c.NumeroConvenio, S: c.Nombres.Max(n => Parecido(nombreFactura, n))))
                                  .OrderByDescending(x => x.S).ToList();
            // Solo decide el nombre si distingue: se parece bien y más que el siguiente.
            if (porParecido[0].S >= 0.6 && porParecido[0].S > porParecido[1].S) return (porParecido[0].NumeroConvenio, true);
        }
        var deLaRed = red?.Convenios.FirstOrDefault(r => pool.Any(c => c.NumeroConvenio == r.NumeroConvenio));
        if (deLaRed != null) return (deLaRed.NumeroConvenio, false);
        return (pool.Max(c => c.NumeroConvenio), false);
    }

    private static void EvaluarRed(PrestadorVerificado p, RedDelPlan red, int? convenioElegido = null, IReadOnlyDictionary<int, string>? nombres = null)
    {
        var f = Fuente(p, FuentesPrestador.Red);
        var plan = red.Plan ?? "su plan";
        nombres ??= NombresDeConvenios(null, red);
        string Nm(RedConvenio x) => nombres.TryGetValue(x.NumeroConvenio, out var n) ? n : "el prestador";
        // La evidencia: las redes del plan y las del convenio, como están en Armonix. Sin ellas, el texto de antes.
        var redesPlan = red.RedesDelPlan.Count > 0 ? $"; el plan {plan} usa {(red.RedesDelPlan.Count == 1 ? "la red" : "las redes")} {Lista(red.RedesDelPlan)}" : "";
        // El convenio de la factura (el mismo de «nuestra base»); sin elegido, el primero de la consulta.
        var c = red.Convenios.FirstOrDefault(x => x.NumeroConvenio == convenioElegido) ?? red.Convenios.FirstOrDefault();
        var orden = c == null ? new List<RedConvenio>() : new[] { c }.Concat(red.Convenios.Where(x => x != c)).ToList();
        if (c == null)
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
        var enConvenio = c.Convenio == "EN CONVENIO";
        // Por su nombre; si no está en convenio, con su estado: «García Velásquez María Eloísa» (sin convenio).
        var quien = enConvenio ? Nm(c) : $"{Nm(c)} ({(c.Convenio ?? "sin convenio").ToLowerInvariant()})";
        var niveles = $"el prestador es de nivel {c.NivelDesde} a {c.NivelHasta} y el contrato de nivel {red.Nivel}";
        var nivelesDe = $"{Nm(c)} es de nivel {c.NivelDesde} a {c.NivelHasta} y el contrato de nivel {red.Nivel}";
        var yaContados = 1;   // convenios del RUC ya nombrados en el resumen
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
                // Ningún convenio del RUC está en la red del plan (si uno lo estuviera, vendría primero): se dice dónde está
                // cada uno. Savercorp: «Semedic Centro Médico» no está en ninguna red y «Semedic» está en PRO.
                if (redesPlan.Length == 0) f.Resumen = $"fuera de la red del plan {plan} ({quien})";
                else
                {
                    var cada = orden.Take(3).Select((x, i) =>
                    {
                        var el = i == 0 ? quien : Nm(x);
                        return x.Redes.Count > 0 ? $"{el} está en {Lista(x.Redes)}" : $"{el} no está en ninguna red";
                    });
                    f.Resumen = $"fuera de su red: en Armonix {string.Join(" y ", cada)}{redesPlan}";
                    yaContados = Math.Min(3, red.Convenios.Count);
                }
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
        var resto = orden.Skip(yaContados).ToList();
        if (resto.Count > 0)
            f.Resumen += " · con el mismo RUC también: " + string.Join(", ", resto.Take(3).Select(Nm)) + (resto.Count > 3 ? $" y {resto.Count - 3} más" : "");
    }

    /// <summary>
    /// Cómo se nombra cada convenio de un RUC en el texto: su nombre comercial (o el del prestador), entre comillas latinas.
    /// Si dos se llaman igual, se les agrega el tipo (clínica/hospital, centro de médicos…) para distinguirlos.
    /// </summary>
    public static Dictionary<int, string> NombresDeConvenios(ConveniosNuestros? nuestra, RedDelPlan? red)
    {
        var datos = new Dictionary<int, (string Nombre, string? Tipo)>();
        foreach (var c in nuestra?.Convenios ?? new())
        {
            var n = !string.IsNullOrWhiteSpace(c.NombreComercial) ? c.NombreComercial : c.NombrePrestador;
            if (!string.IsNullOrWhiteSpace(n)) datos[c.NumeroConvenio] = (Nombre(n.Trim()), c.TipoPrestador);
        }
        foreach (var r in red?.Convenios ?? new())
            if (!datos.ContainsKey(r.NumeroConvenio) && !string.IsNullOrWhiteSpace(r.Prestador))
                datos[r.NumeroConvenio] = (Nombre(r.Prestador.Trim()), r.TipoPrestador);
        var repetidos = datos.Values.GroupBy(v => v.Nombre, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key)
                             .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return datos.ToDictionary(kv => kv.Key, kv => "«" + kv.Value.Nombre + "»"
            + (repetidos.Contains(kv.Value.Nombre) && !string.IsNullOrWhiteSpace(kv.Value.Tipo) ? " (" + kv.Value.Tipo!.Trim().ToLowerInvariant() + ")" : ""));
    }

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
        foreach (var p in lista)
        {
            sb.AppendLine($"- {p.Nombre ?? "(sin nombre)"} · RUC {p.Ruc}{(p.Tipo != null ? " · " + p.Tipo.ToLowerInvariant() : "")} · facturas {string.Join(", ", p.Facturas)}");
            foreach (var f in p.Fuentes)
                sb.AppendLine($"  · {f.Nombre}{(f.ConsultadoEn != null ? " (consultado el " + f.ConsultadoEn.Value.ToString("dd/MM/yyyy") + ")" : "")}: {f.Resumen}{(f.Desactualizada ? " [no se pudo actualizar hoy]" : "")}");
            foreach (var a in p.Alertas)
                sb.AppendLine($"  · {(a.Tono == "bad" ? "ALERTA" : "AVISO")} ({FuentesPrestador.Nombre(a.Fuente)}): {a.Texto}");
            if (p.Fuentes.Count == 0) sb.AppendLine("  · No se pudo verificar en ninguna fuente.");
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
