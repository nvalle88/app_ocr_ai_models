// Tipo de reembolso (Studio): cajones laterales, el sobre en el cajón y el avance de una corrida en curso.
//   · [data-tr-abrir="id"] abre el cajón .hp con ese id; [data-tr-cerrar] o Escape lo cierran y el foco vuelve al botón.
//   · [data-tr-sobre="NA-…"] trae el detalle del sobre (Sobre?parcial=true) al cajón #trSobre. Ctrl/Cmd+clic abre la página.
//     El enlace #sobre=NA-… reabre el cajón (así vuelve tras recalificar o revisar).
//   · #trAvance con data-corriendo="1" consulta el avance cada 5 s y recarga al terminar.
//   · form[data-tr-ajax] y a[data-tr-ir] cambian solo las zonas [data-tr-zona], sin recargar (ver abajo). Las listas
//     tienen la barra de filtros FUERA de su zona: buscar, limpiar, un chip o el paginado no rearman los filtros.
//   · [data-tr-limpiar] vacía los filtros de su formulario y busca. details[data-tr-multi]: filtro de selección múltiple.
//   · [data-tr-recargar="10"] refresca solo esa zona cada N segundos mientras haya una corrida en curso.
//   · Prompt de la IA: #trTexto avisa si hay cambios sin guardar frente a la versión vigente, muestra qué cambia,
//     avisa si falta {TIPOS} y pregunta antes de salir; las versiones muestran su cambio frente a la anterior.
(function () {
    var abiertoPor = null;

    function abrir(p, desde) {
        if (!p) return;
        document.querySelectorAll('.hp.is-abierto').forEach(function (o) { if (o !== p) cerrar(o, true); });
        p.hidden = false;
        requestAnimationFrame(function () { requestAnimationFrame(function () { p.classList.add('is-abierto'); }); });
        abiertoPor = desde || null;
        var x = p.querySelector('[data-tr-cerrar]');
        if (x) setTimeout(function () { try { x.focus({ preventScroll: true }); } catch (e) { x.focus(); } }, 60);
    }

    function cerrar(p, sinFoco) {
        if (!p || p.hidden) return;
        p.classList.remove('is-abierto');
        setTimeout(function () { if (!p.classList.contains('is-abierto')) p.hidden = true; }, 300);
        if (p.id === 'trSobre' && location.hash.indexOf('#sobre=') === 0) history.replaceState(null, '', location.pathname + location.search);
        if (!sinFoco && abiertoPor && document.contains(abiertoPor)) { try { abiertoPor.focus(); } catch (e) { /* nada */ } }
        abiertoPor = null;
    }

    function sobre(numero, desde) {
        var p = document.getElementById('trSobre');
        var cuerpo = document.getElementById('trSobreCuerpo');
        if (!p || !cuerpo) return false;
        var volver = location.pathname + location.search;
        var url = (p.getAttribute('data-url') || '/Studio/TipoReembolso/Sobre') + '?numero=' + encodeURIComponent(numero);
        document.getElementById('trSobreT').textContent = numero;
        document.getElementById('trSobrePagina').href = url;
        cuerpo.innerHTML = '<div class="tr-vacio">Cargando el sobre…</div>';
        abrir(p, desde);
        history.replaceState(null, '', volver + '#sobre=' + encodeURIComponent(numero));
        fetch(url + '&parcial=true&volver=' + encodeURIComponent(volver), { credentials: 'same-origin', cache: 'no-store' })
            .then(function (r) { if (!r.ok) throw new Error(r.status); return r.text(); })
            .then(function (html) { cuerpo.innerHTML = html; })
            .catch(function () { cuerpo.innerHTML = '<div class="tr-vacio">No se pudo traer el sobre. <a href="' + url + '">Ábrelo en su página</a>.</div>'; });
        return true;
    }

    document.addEventListener('click', function (e) {
        if (!e.target.closest) return;
        var a = e.target.closest('[data-tr-abrir]');
        if (a) { abrir(document.getElementById(a.getAttribute('data-tr-abrir')), a); return; }
        var s = e.target.closest('[data-tr-sobre]');
        if (s && !e.ctrlKey && !e.metaKey && !e.shiftKey && e.button === 0) {
            if (sobre(s.getAttribute('data-tr-sobre'), s)) e.preventDefault();
            return;
        }
        var c = e.target.closest('[data-tr-cerrar]');
        if (c) { cerrar(c.closest('.hp')); }
    });

    document.addEventListener('keydown', function (e) {
        if (e.key !== 'Escape') return;
        document.querySelectorAll('.hp.is-abierto').forEach(function (p) { cerrar(p); });
    });

    // CSV o vista: el archivo solo se pide si se elige CSV.
    document.addEventListener('change', function (e) {
        var r = e.target.closest && e.target.closest('[data-tr-csv]');
        if (!r) return;
        var f = document.getElementById('trCsv');
        if (f) { f.disabled = r.getAttribute('data-tr-csv') !== '1'; if (!f.disabled) f.focus(); }
    });

    // Armar una regla: cada condición muestra solo el campo de su tipo (los demás van apagados y no se envían).
    function condicion(sel) {
        var caja = document.querySelector('[data-tr-valores="' + sel.getAttribute('data-tr-cond') + '"]');
        if (!caja) return;
        caja.querySelectorAll('[data-para]').forEach(function (c) {
            var si = c.getAttribute('data-para') === sel.value;
            c.hidden = !si; c.disabled = !si;
        });
    }
    function iniciar(raiz) {
        raiz.querySelectorAll('[data-tr-cond]').forEach(function (s) { condicion(s); });
        prompt();
    }

    // ── Prompt de la IA: cambios sin guardar y control de versiones ─────────────────────────────────────────────
    function normal(t) { return (t || '').replace(/\r\n/g, '\n').split('\n').map(function (l) { return l.replace(/\s+$/, ''); }).join('\n').trim(); }

    // Diferencia por líneas (subsecuencia común más larga). Devuelve [{t:' '|'+'|'-', l:'línea'}].
    function diferencia(a, b) {
        a = normal(a).split('\n'); b = normal(b).split('\n');
        var n = a.length, m = b.length, i, j, L = [];
        for (i = 0; i <= n; i++) { L.push(new Array(m + 1).fill(0)); }
        for (i = n - 1; i >= 0; i--) for (j = m - 1; j >= 0; j--) L[i][j] = a[i] === b[j] ? L[i + 1][j + 1] + 1 : Math.max(L[i + 1][j], L[i][j + 1]);
        var r = []; i = 0; j = 0;
        while (i < n && j < m) {
            if (a[i] === b[j]) { r.push({ t: ' ', l: a[i] }); i++; j++; }
            else if (L[i + 1][j] >= L[i][j + 1]) r.push({ t: '-', l: a[i++] });
            else r.push({ t: '+', l: b[j++] });
        }
        while (i < n) r.push({ t: '-', l: a[i++] });
        while (j < m) r.push({ t: '+', l: b[j++] });
        return r;
    }

    // Pinta solo lo que cambia, con dos líneas de contexto alrededor.
    function pintarDiferencia(caja, d) {
        caja.textContent = '';
        var cambios = d.filter(function (x) { return x.t !== ' '; }).length;
        if (!cambios) { caja.textContent = 'Sin cambios.'; return 0; }
        var ver = d.map(function (x, k) {
            for (var q = Math.max(0, k - 2); q <= Math.min(d.length - 1, k + 2); q++) if (d[q].t !== ' ') return true;
            return false;
        });
        var saltado = false;
        d.forEach(function (x, k) {
            if (!ver[k]) { if (!saltado) { var s = document.createElement('div'); s.className = 'tr-diff-salto'; s.textContent = '…'; caja.appendChild(s); } saltado = true; return; }
            saltado = false;
            var div = document.createElement('div');
            div.className = x.t === '+' ? 'is-mas' : x.t === '-' ? 'is-menos' : '';
            div.textContent = (x.t === ' ' ? '  ' : x.t + ' ') + x.l;
            caja.appendChild(div);
        });
        return cambios;
    }

    function textoVersion(v) { var t = document.querySelector('textarea[data-tr-version="' + v + '"]'); return t ? t.value : null; }

    var promptSucio = false;
    function prompt() {
        var t = document.getElementById('trTexto');
        if (!t) return;
        var orig = t.getAttribute('data-original') || '';
        var sucio = normal(t.value) !== normal(orig);
        promptSucio = sucio;
        var est = document.getElementById('trBorradorEst');
        if (est) {
            est.textContent = sucio ? 'Cambios sin guardar' : 'Igual a la versión ' + t.getAttribute('data-version');
            est.classList.toggle('is-sucio', sucio);
        }
        var sinTipos = document.getElementById('trSinTipos');
        if (sinTipos) sinTipos.hidden = t.value.indexOf('{TIPOS}') >= 0;
        var cambios = document.getElementById('trCambios');
        if (cambios) {
            cambios.hidden = !sucio;
            if (sucio) {
                var n = pintarDiferencia(document.getElementById('trDiff'), diferencia(orig, t.value));
                document.getElementById('trCambiosN').textContent = '(' + n + ' línea' + (n === 1 ? '' : 's') + ')';
            }
        }
        var g = document.getElementById('trGuardar');
        if (g) g.title = sucio ? '' : 'No hay cambios frente a la versión vigente';
    }
    var promptT = null;
    document.addEventListener('input', function (e) {
        if (e.target.id !== 'trTexto') return;
        clearTimeout(promptT); promptT = setTimeout(prompt, 150);
    });
    window.addEventListener('beforeunload', function (e) {
        if (!promptSucio || enviandoPrompt) return;
        e.preventDefault(); e.returnValue = '';
    });
    var enviandoPrompt = false;

    document.addEventListener('click', function (e) {
        if (!e.target.closest) return;
        // Cambiar la lista fija de tipos por {TIPOS} (y el JSON que la repetía).
        if (e.target.closest('#trPonerTipos')) {
            var t = document.getElementById('trTexto');
            var v = t.value.replace(/\r\n/g, '\n');
            var nuevo = v.replace(/^Tipos posibles[^\n]*\n(?:[^\n]+\n)*/m, 'Tipos posibles (solo estos):\n{TIPOS}\n');
            if (nuevo === v) nuevo = v + '\n\nTipos posibles (solo estos):\n{TIPOS}';
            nuevo = nuevo.replace(/"categoria"\s*:\s*"[A-Z_|]+"/, '"categoria":"CODIGO_DEL_TIPO o NINGUNA"');
            t.value = nuevo; prompt(); t.focus();
            return;
        }
        // Llevar una versión (o el texto del agente) al borrador.
        var u = e.target.closest('[data-tr-usar]');
        if (u) {
            var txt = textoVersion(u.getAttribute('data-tr-usar')), ta = document.getElementById('trTexto');
            if (txt == null || !ta) return;
            if (promptSucio && !confirm('El borrador tiene cambios sin guardar. ¿Reemplazarlo?')) return;
            ta.value = txt; prompt();
            ta.scrollIntoView({ behavior: 'smooth', block: 'center' }); ta.focus({ preventScroll: true });
        }
    });

    // Al abrir una versión, se pinta su cambio frente a la anterior.
    document.addEventListener('toggle', function (e) {
        var d = e.target;
        if (!d.matches || !d.matches('details[data-tr-diff]') || !d.open) return;
        var contra = d.getAttribute('data-tr-contra');
        var caja = d.querySelector('[data-tr-diff-de]');
        if (!contra || !caja || caja.getAttribute('data-listo')) return;
        pintarDiferencia(caja, diferencia(textoVersion(contra), textoVersion(d.getAttribute('data-tr-diff'))));
        caja.setAttribute('data-listo', '1');
    }, true);
    document.addEventListener('change', function (e) {
        var s = e.target.closest && e.target.closest('[data-tr-cond]');
        if (!s) return;
        condicion(s);
        var v = document.querySelector('[data-tr-valores="' + s.getAttribute('data-tr-cond') + '"] [data-para]:not([hidden])');
        if (v) v.focus();
    });
    iniciar(document);

    // ── Cambios sin recargar la página ─────────────────────────────────────────────────────────────────────────
    // Un form[data-tr-ajax] o un enlace a[data-tr-ir] / dentro de [data-tr-nav] se pide por fetch; de la respuesta
    // (la misma página, tras la redirección del POST) se reemplazan solo las zonas [data-tr-zona] por su id:
    // las de data-tr-zonas / data-tr-ir, o todas. El aviso de #trAvisos sale además como toast abajo a la derecha.
    var toastT = null;
    function toast(zona) {
        var av = zona && zona.querySelector('.tr-aviso:not([style])');
        var viejo = document.querySelector('.tr-toast');
        if (viejo) viejo.remove();
        if (!av) return;
        var t = av.cloneNode(true);
        t.classList.add('tr-toast');
        document.body.appendChild(t);
        clearTimeout(toastT);
        toastT = setTimeout(function () { t.remove(); }, av.classList.contains('is-error') ? 7000 : 3500);
    }

    function zonasDe(lista) {
        var ids = (lista || '').split(/\s+/).filter(Boolean);
        if (ids.length) return ids;
        return Array.prototype.map.call(document.querySelectorAll('[data-tr-zona][id]'), function (z) { return z.id; });
    }

    // La última búsqueda en curso: si se pide otra antes de que llegue, la anterior se cancela (no pisa a la nueva).
    var vigente = null;
    function traer(url, opciones, ids, historia, silencioso) {
        opciones = opciones || {};
        if (!opciones.method && !silencioso && window.AbortController) {
            if (vigente) vigente.abort();
            vigente = new AbortController(); opciones.signal = vigente.signal;
        }
        // Mientras llega: lo de la zona se atenúa y corre una barra fina arriba (los refrescos de fondo no se notan).
        if (!silencioso) ids.forEach(function (id) { var z = document.getElementById(id); if (z) z.classList.add('is-cargando'); });
        opciones.credentials = 'same-origin'; opciones.cache = 'no-store';
        // X-Requested-With: el servidor devuelve la vista sin el marco (_Zonas). X-Tr-Zonas: la pantalla que sabe hacerlo
        // (la bandeja) devuelve solo esas zonas y hace solo sus consultas.
        opciones.headers = { 'X-Requested-With': 'fetch', 'X-Tr-Zonas': ids.join(' ') };
        return fetch(url, opciones).then(function (r) {
            if (!r.ok) throw new Error(r.status);
            return r.text().then(function (html) { return { html: html, url: r.url }; });
        }).then(function (x) {
            var doc = new DOMParser().parseFromString(x.html, 'text/html');
            var faltan = ids.filter(function (id) { return !doc.getElementById(id); });
            // La respuesta no es esta página (sesión vencida, otra pantalla): se navega de verdad.
            if (faltan.length === ids.length) { location.href = x.url; return; }
            ids.forEach(function (id) {
                var nuevo = doc.getElementById(id), viejo = document.getElementById(id);
                if (nuevo && viejo) { viejo.replaceWith(nuevo); iniciar(nuevo); }
                else if (viejo) viejo.classList.remove('is-cargando');
            });
            if (historia === 'push') history.pushState(null, '', x.url); else history.replaceState(null, '', x.url + location.hash);
            if (doc.title) document.title = doc.title;
            sincronizar(x.url);
            if (ids.indexOf('trAvisos') >= 0) toast(document.getElementById('trAvisos'));
        }).catch(function (err) {
            ids.forEach(function (id) { var z = document.getElementById(id); if (z) z.classList.remove('is-cargando'); });
            if (err && err.name === 'AbortError') return;      // la reemplazó otra búsqueda
            if (!silencioso) location.href = url;
        });
    }

    // Los filtros quedan fuera de las zonas: tras cada cambio se ponen como dice la URL (un chip, el paginado, Atrás).
    // Un campo data-tr-fijo (la corrida, el tipo) conserva su valor si la URL no lo trae.
    function sincronizar(url) {
        var p = new URL(url, location.href).searchParams;
        document.querySelectorAll('form[data-tr-ajax]').forEach(function (f) {
            if ((f.getAttribute('method') || 'get').toLowerCase() !== 'get') return;
            f.querySelectorAll('input[name], select[name]').forEach(function (i) {
                var v = p.getAll(i.name);
                if (i.type === 'checkbox' || i.type === 'radio') i.checked = v.indexOf(i.value) >= 0;
                else if (i.type !== 'submit' && i.type !== 'button' && !(i.hasAttribute('data-tr-fijo') && !v.length)) i.value = v.length ? v[0] : '';
            });
            f.querySelectorAll('details[data-tr-multi]').forEach(pintarMulti);
        });
    }

    // Limpiar filtros: vacía los campos del formulario (menos los data-tr-fijo) y busca.
    function limpiar(f) {
        if (!f) return;
        f.querySelectorAll('input, select').forEach(function (i) {
            if (i.hasAttribute('data-tr-fijo') || i.type === 'submit' || i.type === 'button') return;
            if (i.type === 'checkbox' || i.type === 'radio') i.checked = false;
            else if (i.tagName === 'SELECT') i.selectedIndex = 0;
            // Las fechas con valor por defecto (los últimos 15 días de la bandeja) vuelven a él, no quedan vacías.
            else i.value = i.getAttribute('data-tr-defecto') || '';
        });
        f.querySelectorAll('details[data-tr-multi]').forEach(function (d) { buscarEnMulti(d, ''); pintarMulti(d); d.removeAttribute('open'); });
        if (f.requestSubmit) f.requestSubmit(); else f.submit();
    }

    // ── Filtro de selección múltiple (Views/Shared/_FiltroMultiple) ────────────────────────────────────────────
    // Marcar no busca: se aplica con Buscar. El campo dice «Quito, Guayaquil» o «Quito y 3 más» y cuántos hay.
    function sinTildes(s) { return (s || '').normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase(); }
    function pintarMulti(d) {
        var textos = [];
        d.querySelectorAll('.tr-multi-ops input[type=checkbox]').forEach(function (c) { if (c.checked) textos.push(c.parentNode.textContent.trim()); });
        var txt = d.querySelector('.tr-multi-txt'), n = d.querySelector('.tr-multi-n');
        if (!txt || !n) return;
        txt.textContent = !textos.length ? d.getAttribute('data-vacio') : textos.length <= 2 ? textos.join(', ') : textos[0] + ' y ' + (textos.length - 1) + ' más';
        txt.classList.toggle('is-vacio', !textos.length);
        n.textContent = textos.length; n.hidden = !textos.length;
    }
    function buscarEnMulti(d, q) {
        q = sinTildes(q).trim();
        var vis = 0, b = d.querySelector('.tr-multi-bus input');
        if (b && b.value !== q && !q) b.value = '';
        d.querySelectorAll('.tr-multi-ops label').forEach(function (l) { var si = !q || sinTildes(l.textContent).indexOf(q) >= 0; l.hidden = !si; if (si) vis++; });
        var nada = d.querySelector('.tr-multi-nada'); if (nada) nada.hidden = vis > 0;
    }
    function cerrarMultis(salvo) {
        document.querySelectorAll('details[data-tr-multi][open]').forEach(function (d) { if (d !== salvo) d.removeAttribute('open'); });
    }
    document.addEventListener('change', function (e) {
        var d = e.target.closest && e.target.closest('details[data-tr-multi]');
        if (d && e.target.type === 'checkbox') pintarMulti(d);
    });
    document.addEventListener('input', function (e) {
        var b = e.target.closest && e.target.closest('.tr-multi-bus');
        if (b) buscarEnMulti(b.closest('details'), e.target.value);
    });
    document.addEventListener('keydown', function (e) {
        if (!e.target.closest) return;
        // Enter dentro del desplegable no busca: en una casilla la marca, en el buscador no hace nada.
        if (e.key === 'Enter' && e.target.closest('.tr-multi-menu') && (e.target.type === 'checkbox' || e.target.type === 'search')) {
            e.preventDefault();
            if (e.target.type === 'checkbox') e.target.click();
        }
        if (e.key === 'Escape') {
            var d = e.target.closest('details[data-tr-multi][open]') || document.querySelector('details[data-tr-multi][open]');
            if (d) { d.removeAttribute('open'); var s = d.querySelector('summary'); if (s) s.focus(); e.stopPropagation(); }
        }
    }, true);
    document.addEventListener('toggle', function (e) {
        var d = e.target;
        if (!d.matches || !d.matches('details[data-tr-multi]')) return;
        if (d.open) {
            cerrarMultis(d);
            var m = d.querySelector('.tr-multi-menu');
            m.classList.remove('is-izq');
            if (m.getBoundingClientRect().right > document.documentElement.clientWidth - 8) m.classList.add('is-izq');   // el de la orilla abre hacia la izquierda
            var b = d.querySelector('.tr-multi-bus input'); if (b) b.focus();
        } else buscarEnMulti(d, '');
    }, true);
    document.addEventListener('click', function (e) {
        if (!e.target.closest) return;
        var q = e.target.closest('[data-tr-multi-quitar]');
        if (q) {
            var d = q.closest('details');
            d.querySelectorAll('.tr-multi-ops input[type=checkbox]').forEach(function (c) { c.checked = false; });
            pintarMulti(d);
            return;
        }
        var l = e.target.closest('[data-tr-multi-listo]');
        if (l) { var dl = l.closest('details'); dl.removeAttribute('open'); dl.querySelector('summary').focus(); return; }
        if (!e.target.closest('details[data-tr-multi]')) cerrarMultis(null);
        var lim = e.target.closest('[data-tr-limpiar]');
        if (lim) { e.preventDefault(); limpiar(lim.form || lim.closest('form') || document.querySelector('form[data-tr-ajax][method=get]')); }
    });

    document.addEventListener('submit', function (e) {
        var f = e.target;
        if (!f.matches || !f.matches('form[data-tr-ajax]') || !window.fetch) return;
        e.preventDefault();
        // Un botón con formaction / data-tr-zonas manda a otra acción y cambia otras zonas.
        var sub = e.submitter;
        var get = (f.getAttribute('method') || 'get').toLowerCase() === 'get';
        var ids = zonasDe((sub && sub.getAttribute('data-tr-zonas')) || f.getAttribute('data-tr-zonas'));
        // Un aviso solo sale de un cambio (POST); buscar no lo pide.
        if (!get && ids.indexOf('trAvisos') < 0 && document.getElementById('trAvisos')) ids.push('trAvisos');
        var datos = new FormData(f);
        // Un chip de estado es un botón del formulario: su valor reemplaza al del campo oculto, no se suma.
        if (sub && sub.name) datos.set(sub.name, sub.value);
        var url = (sub && sub.getAttribute('formaction')) || f.getAttribute('action') || location.pathname;
        if (sub && sub.getAttribute('formaction')) enviandoPrompt = true;
        var p;
        if (get) {
            // En la URL van solo los filtros puestos.
            var qs = new URLSearchParams();
            datos.forEach(function (v, k) { if (typeof v === 'string' && v.trim() !== '') qs.append(k, v.trim()); });
            var s = qs.toString();
            cerrarMultis(null);
            p = traer(url + (s ? (url.indexOf('?') < 0 ? '?' : '&') + s : ''), null, ids, 'push');
        }
        else {
            f.querySelectorAll('button').forEach(function (b) { b.disabled = true; });
            p = traer(url, { method: 'POST', body: datos }, ids, 'replace');
        }
        // Un formulario del cajón del sobre (revisar, recalificar): al volver, se trae otra vez el sobre.
        var enSobre = f.closest('#trSobre');
        if (enSobre) p.then(function () { var n = document.getElementById('trSobreT'); if (n && document.contains(enSobre)) sobre(n.textContent, null); });
        if (f.hasAttribute('data-tr-cierra')) p.then(function () { var h = f.closest('.hp'); if (h) { cerrar(h); f.reset(); } });
        p.then(function () { f.querySelectorAll('button').forEach(function (b) { b.disabled = false; }); enviandoPrompt = false; });
    });

    document.addEventListener('click', function (e) {
        if (!e.target.closest || e.ctrlKey || e.metaKey || e.shiftKey || e.button !== 0 || !window.fetch) return;
        var a = e.target.closest('a[data-tr-ir], [data-tr-nav] a[href]');
        if (!a) return;
        e.preventDefault();
        traer(a.href, null, zonasDe(a.getAttribute('data-tr-ir')), 'push');
    });

    if (document.querySelector('[data-tr-zona]')) {
        window.addEventListener('popstate', function () {
            traer(location.href, null, zonasDe('').filter(function (id) { return id !== 'trAvisos'; }), 'replace');
        });
    }

    // Reabrir el sobre tras volver de recalificar o revisar.
    var m = /^#sobre=(.+)$/.exec(location.hash);
    if (m) sobre(decodeURIComponent(m[1]), null);

    // Avance de la corrida en curso.
    var av = document.getElementById('trAvance');
    if (av && av.getAttribute('data-corriendo') === '1') {
        var t = setInterval(function () {
            fetch(av.getAttribute('data-url'), { credentials: 'same-origin', cache: 'no-store' }).then(function (r) { return r.json(); }).then(function (x) {
                if (x.estado !== 'EnCola' && x.estado !== 'Corriendo') { clearInterval(t); location.reload(); return; }
                var est = document.getElementById('trEstado');
                if (est) est.textContent = 'Corriendo: ' + x.procesados.toLocaleString('es-EC') + ' de ' + x.total.toLocaleString('es-EC');
            }).catch(function () { /* se reintenta en el siguiente ciclo */ });
        }, 5000);
    }

    // Corrida en curso: cada N segundos se refresca solo su zona, sin atenuarla; al terminar, la zona nueva trae
    // data-tr-recargar vacío (Razor no quita un data-* nulo: lo pinta vacío) y se deja de pedir.
    var rec = document.querySelector('[data-tr-recargar][id]:not([data-tr-recargar=""])');
    if (rec) {
        var cada = (parseInt(rec.getAttribute('data-tr-recargar'), 10) || 10) * 1000;
        var refrescar = function () {
            var z = document.querySelector('[data-tr-recargar][id]:not([data-tr-recargar=""])');
            if (!z) return;
            if (document.querySelector('.hp.is-abierto')) { setTimeout(refrescar, cada); return; }
            traer(location.href, null, [z.id], 'replace', true).then(function () { setTimeout(refrescar, cada); });
        };
        setTimeout(refrescar, cada);
    }
    // Mandar a Zendesk. form[data-tr-sel]: las casillas de las filas son suyas (atributo form); «Marcar esta página»,
    // cuántos van, y los botones se prenden solo con algo marcado. form[data-tr-plan] (la vista previa): el botón dice
    // cuántos van —los que se ponen más los que quedan marcados para sobrescribir— y cuánto tarda; al confirmar se
    // apaga para no mandarlo dos veces.
    // Las apagadas (tickets cerrados en Zendesk) no cuentan ni se marcan con «Marcar esta página».
    function marcas(f) { return Array.prototype.slice.call(document.querySelectorAll('input[type=checkbox][form="' + f.id + '"]:not(:disabled)')); }
    function contarSel(f) {
        var ms = marcas(f), n = ms.filter(function (x) { return x.checked; }).length;
        var t = f.querySelector('[data-tr-sel-n]');
        if (t) t.textContent = n === 0 ? 'Ninguno marcado' : n === 1 ? '1 marcado' : n.toLocaleString('es-EC') + ' marcados';
        f.querySelectorAll('[data-tr-sel-btn]').forEach(function (b) { b.disabled = n === 0; });
        var p = f.querySelector('[data-tr-sel-pagina]');
        if (p) { p.checked = n > 0 && n === ms.length; p.indeterminate = n > 0 && n < ms.length; }
    }
    function duracion(n, pm) {
        var min = Math.ceil(n / Math.max(1, pm));
        if (min <= 1) return 'menos de un minuto';
        if (min < 60) return 'unos ' + min + ' minutos';
        var h = Math.floor(min / 60), m = min % 60;
        return 'unas ' + h + ' h' + (m > 0 ? ' ' + m + ' min' : '');
    }
    function plan(f) {
        var base = parseInt(f.getAttribute('data-base'), 10) || 0, marc = 0;
        f.querySelectorAll('[data-tr-plan-sob]').forEach(function (x) { if (x.checked) marc++; });
        var n = base + marc, txt = f.querySelector('[data-tr-plan-txt]'), btn = f.querySelector('[data-tr-plan-btn]');
        if (txt) txt.textContent = f.getAttribute('data-verbo') + ' ' + n.toLocaleString('es-EC') + ' ' + (f.getAttribute('data-donde') || 'en Zendesk')
            + (marc > 0 ? ' (' + marc.toLocaleString('es-EC') + (marc === 1 ? ' sobrescribe)' : ' sobrescriben)') : '');
        if (btn && btn.getAttribute('data-apagado') !== '1') btn.disabled = n === 0;
        var d = f.querySelector('[data-tr-plan-dur]'), pm = parseInt(f.getAttribute('data-por-minuto'), 10) || 1;
        if (d) d.textContent = n === 0 ? 'No queda ninguno: marca al menos uno.' : 'Se mandan ' + pm + ' por minuto: ' + duracion(n, pm) + '.';
    }
    document.addEventListener('change', function (e) {
        var x = e.target;
        if (!x || x.type !== 'checkbox' || !x.matches) return;
        if (x.matches('[data-tr-plan-sob]')) { plan(x.closest('form[data-tr-plan]')); return; }
        if (x.matches('[data-tr-sel-pagina]')) {
            var f = x.closest('form[data-tr-sel]');
            marcas(f).forEach(function (m) { m.checked = x.checked; });
            contarSel(f); return;
        }
        var id = x.getAttribute('form'), g = id && document.getElementById(id);
        if (g && g.matches('form[data-tr-sel]')) contarSel(g);
    });
    document.addEventListener('click', function (e) {
        var b = e.target.closest && e.target.closest('[data-tr-plan-todos]');
        if (!b) return;
        var f = b.closest('form[data-tr-plan]'), v = b.getAttribute('data-tr-plan-todos') === '1';
        f.querySelectorAll('[data-tr-plan-sob]').forEach(function (x) { x.checked = v; });
        plan(f);
    });
    document.addEventListener('submit', function (e) {
        var f = e.target;
        if (!f.matches || !f.matches('form[data-tr-plan]')) return;
        var btn = f.querySelector('[data-tr-plan-btn]');
        if (!btn || btn.disabled || f.getAttribute('data-enviando') === '1') { e.preventDefault(); return; }
        f.setAttribute('data-enviando', '1');
        setTimeout(function () { btn.disabled = true; btn.setAttribute('aria-busy', 'true'); }, 0);
    });
    // Al volver con Atrás el navegador puede dejar casillas marcadas: el conteo y los botones se rehacen.
    function iniciarMarcas() {
        document.querySelectorAll('form[data-tr-sel]').forEach(contarSel);
        document.querySelectorAll('form[data-tr-plan]').forEach(function (f) { f.removeAttribute('data-enviando'); plan(f); });
    }
    iniciarMarcas();
    window.addEventListener('pageshow', iniciarMarcas);

    // Diagnósticos de una lista: al escribir (código o nombre) se ofrecen los del catálogo CIE-10. Solo se guarda uno
    // del catálogo: el servidor rechaza lo demás.
    var cieTimer = null, cieUltimo = {};
    document.addEventListener('input', function (e) {
        var i = e.target;
        if (!i.matches || !i.matches('input[data-tr-cie]')) return;
        var q = i.value.trim(), dl = document.getElementById(i.getAttribute('list'));
        if (!dl || q.length < 1 || cieUltimo[dl.id] === q) return;
        clearTimeout(cieTimer);
        cieTimer = setTimeout(function () {
            cieUltimo[dl.id] = q;
            fetch(i.getAttribute('data-tr-cie') + '?q=' + encodeURIComponent(q), { headers: { 'Accept': 'application/json' } })
                .then(function (r) { return r.ok ? r.json() : []; })
                .then(function (xs) {
                    if (i.value.trim() !== q) return;
                    dl.innerHTML = '';
                    xs.forEach(function (x) {
                        var o = document.createElement('option');
                        o.value = x.c; o.label = x.c + ' · ' + x.n; o.textContent = x.n;
                        dl.appendChild(o);
                    });
                })
                .catch(function () { });
        }, 200);
    });
})();
