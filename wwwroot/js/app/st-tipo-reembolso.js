// Tipo de reembolso (Studio): cajones laterales, el sobre en el cajón y el avance de una corrida en curso.
//   · [data-tr-abrir="id"] abre el cajón .hp con ese id; [data-tr-cerrar] o Escape lo cierran y el foco vuelve al botón.
//   · [data-tr-sobre="NA-…"] trae el detalle del sobre (Sobre?parcial=true) al cajón #trSobre. Ctrl/Cmd+clic abre la página.
//     El enlace #sobre=NA-… reabre el cajón (así vuelve tras recalificar o revisar).
//   · #trAvance con data-corriendo="1" consulta el avance cada 5 s y recarga al terminar.
//   · form[data-tr-ajax] y a[data-tr-ir] cambian solo las zonas [data-tr-zona], sin recargar (ver abajo).
//   · [data-tr-recargar="10"] recarga la página cada N segundos mientras haya una corrida en curso (lista de corridas).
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

    function traer(url, opciones, ids, historia) {
        ids.forEach(function (id) { var z = document.getElementById(id); if (z) z.classList.add('is-cargando'); });
        opciones = opciones || {};
        opciones.credentials = 'same-origin'; opciones.cache = 'no-store';
        opciones.headers = { 'X-Requested-With': 'fetch' };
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
            });
            // Si cambió el tipo, también cambian las zonas que no se pidieron: se traen todas.
            if (historia === 'push') history.pushState(null, '', x.url); else history.replaceState(null, '', x.url + location.hash);
            document.title = doc.title || document.title;
            toast(document.getElementById('trAvisos'));
        }).catch(function () {
            ids.forEach(function (id) { var z = document.getElementById(id); if (z) z.classList.remove('is-cargando'); });
            location.href = url;
        });
    }

    document.addEventListener('submit', function (e) {
        var f = e.target;
        if (!f.matches || !f.matches('form[data-tr-ajax]') || !window.fetch) return;
        e.preventDefault();
        // Un botón con formaction / data-tr-zonas manda a otra acción y cambia otras zonas.
        var sub = e.submitter;
        var ids = zonasDe((sub && sub.getAttribute('data-tr-zonas')) || f.getAttribute('data-tr-zonas'));
        if (ids.indexOf('trAvisos') < 0 && document.getElementById('trAvisos')) ids.push('trAvisos');
        var datos = new FormData(f);
        if (e.submitter && e.submitter.name) datos.append(e.submitter.name, e.submitter.value);
        var get = (f.getAttribute('method') || 'get').toLowerCase() === 'get';
        var url = (sub && sub.getAttribute('formaction')) || f.getAttribute('action') || location.pathname;
        if (sub && sub.getAttribute('formaction')) enviandoPrompt = true;
        var p;
        if (get) p = traer(url + (url.indexOf('?') < 0 ? '?' : '&') + new URLSearchParams(datos).toString(), null, ids, 'push');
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

    // Filtros: cambiar una lista o una fecha ya filtra (no hay que buscar el botón).
    document.addEventListener('change', function (e) {
        var c = e.target;
        if (!c.closest || !c.matches('.tr-filtrar select, .tr-filtrar input[type=date]')) return;
        var f = c.closest('form');
        if (f.requestSubmit) f.requestSubmit(); else f.submit();
    });

    document.addEventListener('click', function (e) {
        if (!e.target.closest || e.ctrlKey || e.metaKey || e.shiftKey || e.button !== 0 || !window.fetch) return;
        var a = e.target.closest('a[data-tr-ir], [data-tr-nav] a[href]');
        if (!a) return;
        e.preventDefault();
        traer(a.href, null, zonasDe(a.getAttribute('data-tr-ir')), 'push');
    });

    if (document.querySelector('[data-tr-zona]')) {
        window.addEventListener('popstate', function () { traer(location.href, null, zonasDe(''), 'replace'); });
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

    var rec = document.querySelector('[data-tr-recargar]');
    if (rec) setTimeout(function () { if (!document.querySelector('.hp.is-abierto')) location.reload(); }, (parseInt(rec.getAttribute('data-tr-recargar'), 10) || 10) * 1000);
})();
