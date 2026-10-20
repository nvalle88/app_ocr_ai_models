// Historial del paciente en Armonix (12 meses). Cada [data-historial-url] se pide EN SEGUNDO PLANO al abrir la pantalla:
//   · data-hist-chip="<selector>"  pone el chip en ese lugar (la ficha del caso), con «Revisando…» mientras llega;
//   · data-hist-tab                 agrega la pestaña «Historial» a la izquierda (junto a Soportes y Zendesk);
//   · data-hist-resumen             pone el resumen visible dentro del propio marcador (tarjeta de Buscar).
// El panel flotante va al <body> y lo abren el chip, la pestaña o «Ver todo»; lo cierran la X o Escape. Si el paciente no
// está identificado y el sobre no se liquidó, el servidor responde vacío (204) y no se muestra nada.
(function () {
    var KEY_ANCHO = 'audHistAncho';
    var abiertoPor = null;

    function panel(id) { return document.getElementById(id); }
    function abiertos() { return [].slice.call(document.querySelectorAll('.hp.is-abierto')); }

    function pestana(p, nombre) {
        var hay = false;
        p.querySelectorAll('[data-hist-tab]').forEach(function (b) {
            var si = b.getAttribute('data-hist-tab') === nombre; hay = hay || si;
            b.setAttribute('aria-selected', si ? 'true' : 'false');
            b.tabIndex = si ? 0 : -1;
        });
        if (!hay) return false;
        p.querySelectorAll('[data-hist-panel]').forEach(function (x) { x.hidden = x.getAttribute('data-hist-panel') !== nombre; });
        return true;
    }

    // Lleva a la tarjeta de una atención (en su pestaña) y la resalta un momento.
    function irA(hp, cardId) {
        var card = document.getElementById(cardId);
        var tp = card && card.closest('[data-hist-panel]');
        if (!hp || !card || !tp) return;
        pestana(hp, tp.getAttribute('data-hist-panel'));
        card.scrollIntoView({ block: 'center', behavior: 'smooth' });
        card.classList.add('is-resaltada');
        setTimeout(function () { card.classList.remove('is-resaltada'); }, 1600);
    }

    function abrir(id, desde) {
        var p = panel(id);
        if (!p) return;
        abiertos().forEach(function (o) { if (o !== p) cerrar(o, true); });
        if (!p.dataset.listo) {
            var ini = p.getAttribute('data-hist-inicial');
            if (!ini || !pestana(p, ini)) { var b = p.querySelector('[data-hist-tab]'); if (b) pestana(p, b.getAttribute('data-hist-tab')); }
            try { if (localStorage.getItem(KEY_ANCHO) === '1') p.classList.add('is-ancho'); } catch (e) { /* sin almacenamiento */ }
            p.dataset.listo = '1';
        }
        p.hidden = false;
        // un cuadro después: así la transición de entrada se ve
        requestAnimationFrame(function () { requestAnimationFrame(function () { p.classList.add('is-abierto'); }); });
        document.querySelectorAll('[data-hist-abrir="' + id + '"]').forEach(function (b) { b.setAttribute('aria-expanded', 'true'); });
        abiertoPor = desde || null;
        var x = p.querySelector('[data-hist-cerrar]');
        if (x) setTimeout(function () { try { x.focus({ preventScroll: true }); } catch (e) { x.focus(); } }, 60);
    }

    function cerrar(p, sinFoco) {
        if (!p || p.hidden) return;
        p.classList.remove('is-abierto');
        document.querySelectorAll('[data-hist-abrir="' + p.id + '"]').forEach(function (b) { b.setAttribute('aria-expanded', 'false'); });
        setTimeout(function () { if (!p.classList.contains('is-abierto')) p.hidden = true; }, 300);
        if (!sinFoco && abiertoPor && document.contains(abiertoPor)) { try { abiertoPor.focus(); } catch (e) { /* nada */ } }
        abiertoPor = null;
    }

    document.addEventListener('click', function (e) {
        if (!e.target.closest) return;
        var a = e.target.closest('[data-hist-abrir]');
        if (a) {
            var p = panel(a.getAttribute('data-hist-abrir'));
            // Un punto de la línea de tiempo del resumen (Buscar): abre el panel y lleva a esa atención.
            var destino = a.getAttribute('data-hist-ir');
            if (p && destino) {
                var yaAbierto = p.classList.contains('is-abierto');
                if (!yaAbierto) abrir(p.id, a);
                setTimeout(function () { irA(p, destino); }, yaAbierto ? 0 : 340);
                return;
            }
            if (p && p.classList.contains('is-abierto')) cerrar(p); else abrir(a.getAttribute('data-hist-abrir'), a);
            return;
        }
        var hp = e.target.closest('.hp');
        if (!hp) return;
        if (e.target.closest('[data-hist-cerrar]')) { cerrar(hp); return; }
        if (e.target.closest('[data-hist-ancho]')) {
            var ancho = hp.classList.toggle('is-ancho');
            try { localStorage.setItem(KEY_ANCHO, ancho ? '1' : '0'); } catch (x) { /* sin almacenamiento */ }
            return;
        }
        var t = e.target.closest('[data-hist-tab]');
        if (t) { pestana(hp, t.getAttribute('data-hist-tab')); filtrar(hp); return; }
        // Un punto de la línea de tiempo: lleva a su tarjeta (en su pestaña) y la resalta.
        var ir = e.target.closest('[data-hist-ir]');
        if (ir) { irA(hp, ir.getAttribute('data-hist-ir')); return; }
        // En Buscar el visor se abre al costado y el panel lo taparía: se cierra al pedir una liquidación.
        if (e.target.closest('.js-verfuente') && !document.querySelector('.aud-tabs')) setTimeout(function () { cerrar(hp, true); }, 0);
    });

    // ── Buscar y filtrar dentro del panel: texto (sin tildes), reembolso/red/con negativa, prestador, período y orden.
    // El texto busca en todas las tarjetas; los filtros de tipo, negativa y prestador solo en las del historial (las de
    // «Este sobre» son el reclamo del propio sobre). Cada pestaña dice cuántas coinciden.
    function sinTildes(s) { return (s || '').normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase().trim(); }
    function filtrar(hp) {
        var q = sinTildes((hp.querySelector('[data-hist-buscar]') || {}).value);
        var activos = [].slice.call(hp.querySelectorAll('[data-hist-filtro][aria-pressed="true"]')).map(function (b) { return b.getAttribute('data-hist-filtro').split(':'); });
        var prest = (hp.querySelector('[data-hist-prestador]') || {}).value || '';
        var meses = parseInt((hp.querySelector('[data-hist-periodo]') || {}).value, 10) || 12;
        var orden = (hp.querySelector('[data-hist-orden]') || {}).value || 'fecha';
        var corte = new Date(); corte.setMonth(corte.getMonth() - meses);
        var corteIso = corte.toISOString().slice(0, 10);
        var tipos = activos.filter(function (f) { return f[0] === 'tipo'; }).map(function (f) { return f[1]; });
        var negado = activos.some(function (f) { return f[0] === 'negado'; });
        var hayFiltro = !!q || activos.length > 0 || !!prest || meses !== 12 || orden !== 'fecha';
        var total = 0, visibles = 0;
        hp.querySelectorAll('[data-hist-panel]').forEach(function (panel) {
            var tarjetas = [].slice.call(panel.querySelectorAll('.hp-at, .hp-neg'));
            var n = 0;
            tarjetas.forEach(function (c) {
                var del = c.hasAttribute('data-tipo');   // tarjeta del historial (no del reclamo de este sobre)
                var ok = (!q || (c.getAttribute('data-buscar') || '').indexOf(q) >= 0)
                    && (!c.getAttribute('data-fecha') || c.getAttribute('data-fecha') >= corteIso)
                    && (!del || tipos.length === 0 || tipos.indexOf(c.getAttribute('data-tipo')) >= 0)
                    && (!del || !negado || c.getAttribute('data-negado') === '1')
                    && (!del || !prest || c.getAttribute('data-prestador') === prest);
                c.hidden = !ok;
                if (ok) n++;
            });
            // Orden: por fecha (como viene) o por monto. Las tarjetas van juntas: se reacomodan en su mismo lugar, sin mover
            // las notas de la pestaña. «Este sobre» no se reordena: va por reclamo y alcance.
            if (tarjetas.length > 1 && panel.getAttribute('data-hist-panel') !== 'este') {
                var antes = tarjetas[0].previousElementSibling;
                tarjetas.slice().sort(function (a, b) {
                    if (orden === 'monto') return parseFloat(b.getAttribute('data-monto') || 0) - parseFloat(a.getAttribute('data-monto') || 0);
                    return (b.getAttribute('data-fecha') || '').localeCompare(a.getAttribute('data-fecha') || '');
                }).forEach(function (c) { if (antes) antes.after(c); else panel.prepend(c); antes = c; });
            }
            var sin = panel.querySelector('[data-hist-sin]');
            if (sin) sin.hidden = n > 0 || tarjetas.length === 0;
            var tab = hp.querySelector('[data-hist-tab="' + panel.getAttribute('data-hist-panel') + '"] span:not(.is-bad)');
            if (tab) {
                if (!tab.dataset.total) tab.dataset.total = tab.textContent;
                tab.textContent = hayFiltro ? n + '/' + tarjetas.length : tab.dataset.total;
                tab.classList.toggle('is-filtrado', hayFiltro);
            }
            if (!panel.hidden) { total = tarjetas.length; visibles = n; }
        });
        var nn = hp.querySelector('[data-hist-n]');
        if (nn) nn.textContent = hayFiltro ? visibles + ' de ' + total : '';
        var limpiar = hp.querySelector('[data-hist-limpiar]');
        if (limpiar) limpiar.hidden = !hayFiltro;
    }
    document.addEventListener('input', function (e) {
        var hp = e.target.closest ? e.target.closest('.hp') : null;
        if (hp && e.target.matches('[data-hist-buscar]')) filtrar(hp);
    });
    document.addEventListener('change', function (e) {
        var hp = e.target.closest ? e.target.closest('.hp') : null;
        if (hp && e.target.matches('[data-hist-prestador], [data-hist-periodo], [data-hist-orden]')) filtrar(hp);
    });
    document.addEventListener('click', function (e) {
        var hp = e.target.closest ? e.target.closest('.hp') : null;
        if (!hp) return;
        var chip = e.target.closest('[data-hist-filtro]');
        if (chip) {
            var si = chip.getAttribute('aria-pressed') !== 'true';
            chip.setAttribute('aria-pressed', si ? 'true' : 'false');
            // «Reembolso» y «Red» se excluyen entre sí.
            if (si && chip.getAttribute('data-hist-filtro').indexOf('tipo:') === 0)
                hp.querySelectorAll('[data-hist-filtro^="tipo:"]').forEach(function (o) { if (o !== chip) o.setAttribute('aria-pressed', 'false'); });
            filtrar(hp);
            return;
        }
        if (e.target.closest('[data-hist-limpiar]')) {
            var q = hp.querySelector('[data-hist-buscar]'); if (q) q.value = '';
            hp.querySelectorAll('[data-hist-filtro]').forEach(function (o) { o.setAttribute('aria-pressed', 'false'); });
            ['[data-hist-prestador]', '[data-hist-periodo]', '[data-hist-orden]'].forEach(function (s) { var x = hp.querySelector(s); if (x) x.selectedIndex = 0; });
            filtrar(hp);
            if (q) q.focus();
        }
    });

    // Flechas entre pestañas (patrón de pestañas accesibles).
    document.addEventListener('keydown', function (e) {
        var t = e.target.closest ? e.target.closest('[data-hist-tab]') : null;
        if (t && (e.key === 'ArrowRight' || e.key === 'ArrowLeft')) {
            var todas = [].slice.call(t.parentNode.querySelectorAll('[data-hist-tab]'));
            var i = todas.indexOf(t) + (e.key === 'ArrowRight' ? 1 : -1);
            var sig = todas[(i + todas.length) % todas.length];
            pestana(t.closest('.hp'), sig.getAttribute('data-hist-tab'));
            sig.focus(); e.preventDefault();
            return;
        }
        if (e.key !== 'Escape') return;
        if (e.target.matches && e.target.matches('[data-hist-buscar]') && e.target.value) {
            e.target.value = ''; filtrar(e.target.closest('.hp')); e.stopPropagation(); return;
        }
        var abierto = abiertos().pop();
        if (abierto) { cerrar(abierto); e.stopPropagation(); }
    }, true);

    // Los enlaces a Zendesk y a Armonix se abren en una PESTAÑA del mismo navegador (no en una ventana emergente sin barra,
    // que parecía otro navegador), una por sistema: el siguiente clic reusa esa pestaña en lugar de abrir otra. Con Ctrl o
    // Shift, o si el navegador bloquea la apertura, queda el comportamiento normal del enlace (target=_blank).
    document.addEventListener('click', function (e) {
        var a = e.target.closest ? e.target.closest('a[data-ventana]') : null;
        if (!a || e.ctrlKey || e.metaKey || e.shiftKey || e.button !== 0) return;
        var w = window.open(a.href, 'nexus-' + a.getAttribute('data-ventana'));
        if (!w) return;
        e.preventDefault();
        try { w.opener = null; } catch (x) { /* otra página: ya no hay vínculo */ }
        try { w.focus(); } catch (x) { /* nada */ }
    });

    var MENSAJES = {
        cargando: { tono: 'muted', icono: 'fa-spinner fa-spin', texto: 'Revisando las liquidaciones del paciente…' },
        fallo:    { tono: 'warn', icono: 'fa-exclamation-triangle', texto: 'No se pudieron leer las liquidaciones en Armonix', reintentar: true },
        sesion:   { tono: 'warn', icono: 'fa-exclamation-triangle', texto: 'Tu sesión venció: recarga la página' }
    };
    function estado(lugar, clave, reintentar) {
        if (!lugar) return;
        var viejo = lugar.querySelector('.aud-hist-estado');
        if (viejo) viejo.remove();
        var m = MENSAJES[clave];
        if (!m) return;
        var s = document.createElement('span');
        s.className = 'aud-hist-estado aud-chip-' + m.tono;
        s.setAttribute('role', 'status');
        var i = document.createElement('i');
        i.className = 'fa ' + m.icono; i.setAttribute('aria-hidden', 'true');
        s.appendChild(i);
        s.appendChild(document.createTextNode(' ' + m.texto));
        if (m.reintentar && reintentar) {
            var b = document.createElement('button');
            b.type = 'button'; b.className = 'aud-hist-reintentar'; b.textContent = 'Reintentar';
            b.addEventListener('click', reintentar);
            s.appendChild(document.createTextNode(' · '));
            s.appendChild(b);
        }
        lugar.appendChild(s);
    }

    function pestanaLateral(drawer) {
        var tabs = document.querySelector('.aud-tabs');
        if (!tabs || !drawer) return;
        var vieja = tabs.querySelector('.aud-reopen-hist');
        if (vieja) vieja.remove();
        var b = document.createElement('button');
        b.type = 'button'; b.className = 'aud-reopen aud-reopen-hist is-visible';   // is-visible: las pestañas laterales se esconden sin ella
        b.setAttribute('data-hist-abrir', drawer.id); b.setAttribute('aria-controls', drawer.id); b.setAttribute('aria-expanded', 'false');
        b.title = 'Liquidaciones del paciente';
        var i = document.createElement('i'); i.className = 'fa fa-history'; i.setAttribute('aria-hidden', 'true');
        b.appendChild(i); b.appendChild(document.createTextNode(' Liquidaciones'));
        var malas = drawer.querySelectorAll('.hp-senal.is-bad').length, avisos = drawer.querySelectorAll('.hp-senal.is-warn').length;
        if (malas + avisos > 0) {
            var badge = document.createElement('span');
            badge.className = 'hp-tab-badge' + (malas ? ' is-bad' : '');
            badge.textContent = String(malas + avisos);
            badge.title = (malas ? malas + ' alerta(s)' : '') + (malas && avisos ? ' · ' : '') + (avisos ? avisos + ' aviso(s)' : '');
            b.appendChild(badge);
        }
        // Orden fijo, llegue lo que llegue primero: Zendesk, Liquidaciones, Correlación.
        var corr = tabs.querySelector('.aud-reopen-corr');
        if (corr) tabs.insertBefore(b, corr); else tabs.appendChild(b);
    }

    // El ↻ al final del chip de la ficha (una sola pieza con él, como en Preexistencias): vuelve a consultar Armonix sin lo
    // guardado (el servidor guarda lo leído media hora para la pantalla, el dictamen y el chat).
    function conReconsultar(lugarChip, marca) {
        var grupo = document.createElement('div');
        grupo.className = 'aud-hist-grupo';
        while (lugarChip.firstChild) grupo.appendChild(lugarChip.firstChild);
        var b = document.createElement('button');
        b.type = 'button'; b.className = 'aud-hist-reconsultar-btn';
        b.title = 'Volver a consultar las liquidaciones en Armonix'; b.setAttribute('aria-label', 'Volver a consultar las liquidaciones en Armonix');
        var i = document.createElement('i'); i.className = 'fa fa-refresh'; i.setAttribute('aria-hidden', 'true');
        b.appendChild(i);
        b.addEventListener('click', function () { cargar(marca, true, b); });
        grupo.appendChild(b);
        lugarChip.appendChild(grupo);
    }

    function cargar(marca, forzar, boton) {
        var url = marca.getAttribute('data-historial-url') + (forzar ? '&forzar=true' : '');
        var chipSel = marca.getAttribute('data-hist-chip');
        var lugarChip = chipSel ? document.querySelector(chipSel) : null;
        var enResumen = marca.hasAttribute('data-hist-resumen');
        var reintentar = function () { cargar(marca, true); };
        if (boton) {
            if (boton.getAttribute('aria-busy') === 'true') return;   // ya está consultando
            boton.setAttribute('aria-busy', 'true');
            var gira = boton.querySelector('.fa'); if (gira) gira.classList.add('fa-spin');
        } else if (lugarChip) estado(lugarChip, 'cargando');
        if (enResumen) marca.innerHTML = '<p class="hp-res-cargando"><i class="fa fa-spinner fa-spin" aria-hidden="true"></i> Revisando las liquidaciones del paciente en Armonix…</p>';
        var ctl = window.AbortController ? new AbortController() : null;
        var reloj = ctl ? setTimeout(function () { ctl.abort(); }, 45000) : null;
        fetch(url, { credentials: 'same-origin', signal: ctl ? ctl.signal : undefined, headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (r) {
                if (r.redirected) throw 'sesion';
                if (r.status === 204) return '';
                if (r.status !== 200) throw 'fallo';
                return r.text();
            }).then(function (html) {
                estado(lugarChip, null);
                if (enResumen) marca.innerHTML = '';
                if (!html) return;
                var t = document.createElement('template');
                t.innerHTML = html;
                var drawer = t.content.querySelector('[data-hist="panel"] > .hp');
                if (drawer) {
                    var viejo = document.getElementById(drawer.id);
                    if (viejo) viejo.remove();
                    document.body.appendChild(drawer);
                }
                var chip = t.content.querySelector('[data-hist="chip"]');
                if (lugarChip && chip) { lugarChip.innerHTML = chip.innerHTML; conReconsultar(lugarChip, marca); }
                var res = t.content.querySelector('[data-hist="resumen"]');
                if (enResumen && res) marca.innerHTML = res.innerHTML;
                if (marca.hasAttribute('data-hist-tab')) pestanaLateral(drawer);
            }).catch(function (e) {
                if (enResumen) { marca.innerHTML = ''; estado(marca, e === 'sesion' ? 'sesion' : 'fallo', reintentar); }
                else estado(lugarChip, e === 'sesion' ? 'sesion' : 'fallo', reintentar);
            }).finally(function () {
                if (reloj) clearTimeout(reloj);
                if (boton) { boton.removeAttribute('aria-busy'); var g = boton.querySelector('.fa'); if (g) g.classList.remove('fa-spin'); }
            });
    }

    document.addEventListener('DOMContentLoaded', function () {
        // De a uno: en Buscar puede haber varias tarjetas y la base es la misma.
        var marcas = [].slice.call(document.querySelectorAll('[data-historial-url]'));
        marcas.forEach(function (m, i) { setTimeout(function () { cargar(m); }, i * 400); });
    });
})();
