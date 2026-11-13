// El crédito de farmacia del paciente frente al sobre. Al abrir el caso, EN SEGUNDO PLANO como Quejas: el chip
// ([data-cf-slot=chip]), el cajón al <body> y su pestaña «Farmacia» a la izquierda (con cuántas coincidencias hay). Mientras busca,
// el chip lo dice; si falla, «Reintentar». Adentro: lo que coincide con el sobre (un clic lleva a esa compra), el buscador y los
// filtros (Coincide con el sobre · Despachos · Negativas · farmacia). El cajón es el mismo .hp de aud-historial.js.
(function () {
    var ID = 'audCredito';
    var url = null;

    function estado(lugar, clave) {
        var viejo = lugar.querySelector('.aud-visa-estado-carga');
        if (viejo) viejo.remove();
        var m = {
            cargando: { tono: 'muted', icono: 'fa-spinner fa-spin', texto: 'Buscando el crédito de farmacia del paciente…' },
            fallo:    { tono: 'warn', icono: 'fa-exclamation-triangle', texto: 'No se pudo leer el crédito de farmacia', reintentar: true },
            sinPaciente: { tono: 'muted', icono: 'fa-medkit', texto: 'Crédito farmacia: el paciente no está identificado' },
            sesion:   { tono: 'warn', icono: 'fa-exclamation-triangle', texto: 'Tu sesión venció: recarga la página' }
        }[clave];
        if (!m) return;
        var s = document.createElement('span');
        s.className = 'aud-visa-estado-carga aud-hist-estado aud-chip-' + m.tono;
        s.setAttribute('role', 'status');
        var i = document.createElement('i'); i.className = 'fa ' + m.icono; i.setAttribute('aria-hidden', 'true');
        s.appendChild(i); s.appendChild(document.createTextNode(' ' + m.texto));
        if (m.reintentar) {
            var b = document.createElement('button');
            b.type = 'button'; b.className = 'aud-hist-reintentar'; b.textContent = 'Reintentar';
            b.addEventListener('click', function () { cargar(true); });
            s.appendChild(document.createTextNode(' · ')); s.appendChild(b);
        }
        lugar.appendChild(s);
    }

    // La pestaña lateral «Farmacia»: el número es cuántas coincidencias con el sobre hay (roja si una es la misma factura).
    function pestanaLateral(hp) {
        var tabs = document.querySelector('.aud-tabs');
        var vieja = tabs && tabs.querySelector('.aud-reopen-cf');
        if (vieja) vieja.remove();
        if (!tabs || !hp) return;
        var b = document.createElement('button');
        b.type = 'button'; b.className = 'aud-reopen aud-reopen-cf is-visible';
        b.setAttribute('data-hist-abrir', ID); b.setAttribute('aria-controls', ID);
        b.setAttribute('aria-expanded', hp.classList.contains('is-abierto') ? 'true' : 'false');
        b.title = hp.getAttribute('data-cf-chip') || 'Crédito de farmacia';
        var i = document.createElement('i'); i.className = 'fa fa-medkit'; i.setAttribute('aria-hidden', 'true');
        b.appendChild(i); b.appendChild(document.createTextNode(' Farmacia'));
        var n = parseInt(hp.getAttribute('data-cf-alertas') || '0', 10);
        if (n > 0) {
            var badge = document.createElement('span');
            badge.className = 'hp-tab-badge aud-visa-badge' + (hp.getAttribute('data-cf-tono') === 'bad' ? ' is-bad' : '');
            badge.textContent = String(n);
            badge.setAttribute('aria-label', n + (n === 1 ? ' coincidencia con el sobre' : ' coincidencias con el sobre'));
            b.appendChild(badge);
        }
        tabs.appendChild(b);
    }

    function cargar(forzar, boton) {
        var lugar = document.querySelector('[data-cf-slot="chip"]');
        if (!lugar || !url) return;
        if (boton) {
            if (boton.getAttribute('aria-busy') === 'true') return;
            boton.setAttribute('aria-busy', 'true');
            var g = boton.querySelector('.fa'); if (g) g.classList.add('fa-spin');
        } else { lugar.innerHTML = ''; estado(lugar, 'cargando'); }
        var ctl = window.AbortController ? new AbortController() : null;
        var reloj = ctl ? setTimeout(function () { ctl.abort(); }, 45000) : null;
        fetch(url + (forzar ? '&forzar=true' : ''), { credentials: 'same-origin', signal: ctl ? ctl.signal : undefined, headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (r) {
                if (r.redirected) throw 'sesion';
                if (r.status === 204) return '';
                if (r.status !== 200) throw 'fallo';
                return r.text();
            }).then(function (html) {
                lugar.innerHTML = '';
                var viejo = document.getElementById(ID);
                if (!html) { if (viejo) viejo.remove(); pestanaLateral(null); estado(lugar, 'sinPaciente'); return; }
                var t = document.createElement('template');
                t.innerHTML = html;
                var chip = t.content.querySelector('[data-cf="chip"]');
                var nuevo = t.content.querySelector('[data-cf="panel"] > .hp');
                if (chip) lugar.innerHTML = chip.innerHTML;
                if (!nuevo) { if (viejo) viejo.remove(); pestanaLateral(null); return; }
                if (viejo) {
                    if (viejo.classList.contains('is-abierto')) { nuevo.hidden = false; nuevo.classList.add('is-abierto'); nuevo.dataset.listo = '1'; }
                    if (viejo.classList.contains('is-ancho')) nuevo.classList.add('is-ancho');
                    viejo.replaceWith(nuevo);
                } else document.body.appendChild(nuevo);
                pestanaLateral(nuevo);
                document.querySelectorAll('[data-hist-abrir="' + ID + '"]').forEach(function (x) { x.setAttribute('aria-expanded', nuevo.classList.contains('is-abierto') ? 'true' : 'false'); });
            }).catch(function (e) {
                if (!boton) { lugar.innerHTML = ''; estado(lugar, e === 'sesion' ? 'sesion' : 'fallo'); }
            }).finally(function () {
                if (reloj) clearTimeout(reloj);
                if (boton) { boton.removeAttribute('aria-busy'); var g = boton.querySelector('.fa'); if (g) g.classList.remove('fa-spin'); }
            });
    }

    // ── Buscador y filtros: sin tildes ni mayúsculas, todas las palabras (en cualquier orden); un filtro rápido a la vez
    //    (Coincide · Despachos · Negativas) y la farmacia. Nada se borra: lo que no coincide se esconde y «Limpiar» lo trae. ──
    function norm(s) {
        return (s || '').normalize('NFD').replace(/[̀-ͯ]/g, '').toUpperCase().replace(/[^A-Z0-9Ñ]+/g, ' ').trim();
    }
    function aplicar(hp) {
        var caja = hp.querySelector('[data-cf-buscar]');
        var palabras = norm(caja ? caja.value : '').split(' ').filter(Boolean);
        var activo = hp.querySelector('[data-cf-filtro][aria-pressed="true"]');
        var f = activo ? activo.getAttribute('data-cf-filtro') : '';
        var sel = hp.querySelector('[data-cf-farmacia]');
        var farmacia = sel ? sel.value : '';
        var tarjetas = hp.querySelectorAll('.cf-cred');
        var visibles = 0;
        tarjetas.forEach(function (c) {
            var porFiltro = !f || (f === 'venta' && c.getAttribute('data-cf-venta') === '1') || (f === 'sinventa' && c.getAttribute('data-cf-venta') === '0')
                || (f === 'neg' && c.getAttribute('data-cf-neg') === '1') || (f === 'coincide' && c.getAttribute('data-cf-coincide') === '1');
            var porFarmacia = !farmacia || c.getAttribute('data-cf-farmacia') === farmacia;
            var texto = ' ' + (c.getAttribute('data-cf-texto') || '') + ' ';
            var porTexto = palabras.every(function (w) { return texto.indexOf(w) >= 0; });
            c.hidden = !(porFiltro && porFarmacia && porTexto);
            if (!c.hidden) visibles++;
            c.querySelectorAll('.cf-tabla tbody tr').forEach(function (tr) {
                var t = norm(tr.textContent);
                tr.classList.toggle('is-hallado', palabras.length > 0 && palabras.every(function (w) { return t.indexOf(w) >= 0; }));
            });
        });
        // Las alertas de arriba también se buscan (por texto o N° de crédito); los filtros rápidos son de la lista.
        var senales = hp.querySelectorAll('.cf-senal[data-cf-texto]');
        var senalesVisibles = 0;
        senales.forEach(function (sx) {
            var texto = ' ' + (sx.getAttribute('data-cf-texto') || '') + ' ';
            sx.hidden = !palabras.every(function (w) { return texto.indexOf(w) >= 0; });
            if (!sx.hidden) senalesVisibles++;
        });
        var filtrado = !!(f || farmacia || palabras.length);
        var n = hp.querySelector('[data-cf-n]');
        if (n) n.textContent = filtrado ? (palabras.length && senales.length ? senalesVisibles + ' alerta' + (senalesVisibles === 1 ? '' : 's') + ' · ' : '')
                                          + visibles + ' de ' + tarjetas.length + ' créditos' : '';
        var limpiar = hp.querySelector('[data-cf-limpiar]');
        if (limpiar) limpiar.hidden = !filtrado;
        var vacio = hp.querySelector('.cf-vacio');
        if (vacio) vacio.hidden = !filtrado || visibles > 0 || senalesVisibles > 0;
        // Los créditos de otras personas del contrato: su etiqueta y el título de la sección se esconden con sus tarjetas.
        hp.querySelectorAll('.cf-de-otro-cab').forEach(function (p) { var c = p.nextElementSibling; p.hidden = !!(c && c.hidden); });
        var otros = hp.querySelector('.cf-lista-otros');
        if (otros) {
            var alguno = Array.prototype.some.call(otros.querySelectorAll('.cf-cred'), function (c) { return !c.hidden; });
            otros.hidden = !alguno;
            var tit = otros.previousElementSibling; if (tit && tit.classList.contains('cf-otros-tit')) tit.hidden = !alguno;
        }
    }
    function filtro(hp, nombre) {
        hp.querySelectorAll('[data-cf-filtro]').forEach(function (b) {
            var si = b.getAttribute('data-cf-filtro') === nombre && b.getAttribute('aria-pressed') !== 'true';
            b.setAttribute('aria-pressed', si ? 'true' : 'false');
        });
        aplicar(hp);
    }
    function limpiar(hp) {
        var caja = hp.querySelector('[data-cf-buscar]'); if (caja) caja.value = '';
        var sel = hp.querySelector('[data-cf-farmacia]'); if (sel) sel.value = '';
        hp.querySelectorAll('[data-cf-filtro]').forEach(function (b) { b.setAttribute('aria-pressed', 'false'); });
        aplicar(hp);
    }

    document.addEventListener('click', function (e) {
        if (!e.target.closest) return;
        var b = e.target.closest('.hp-credito [data-cf-reconsultar]');
        if (b) { cargar(true, b); return; }
        var f = e.target.closest('.hp-credito [data-cf-filtro]');
        if (f) { filtro(f.closest('.hp'), f.getAttribute('data-cf-filtro')); return; }
        var l = e.target.closest('.hp-credito [data-cf-limpiar]');
        if (l) { limpiar(l.closest('.hp')); return; }
        // Un aviso lleva a su crédito: si los filtros lo tapan, se limpian.
        var ir = e.target.closest('.hp-credito [data-cf-ir]');
        if (ir) {
            var hp = ir.closest('.hp');
            var destino = document.getElementById(ir.getAttribute('data-cf-ir'));
            if (!destino) return;
            if (destino.hidden) limpiar(hp);
            destino.scrollIntoView({ behavior: 'smooth', block: 'start' });
            destino.classList.remove('is-destello'); void destino.offsetWidth; destino.classList.add('is-destello');
        }
    });
    document.addEventListener('input', function (e) {
        var caja = e.target.closest ? e.target.closest('.hp-credito [data-cf-buscar]') : null;
        if (caja) aplicar(caja.closest('.hp'));
    });
    document.addEventListener('change', function (e) {
        var sel = e.target.closest ? e.target.closest('.hp-credito [data-cf-farmacia]') : null;
        if (sel) aplicar(sel.closest('.hp'));
    });

    document.addEventListener('DOMContentLoaded', function () {
        var marca = document.querySelector('[data-credito-url]');
        if (!marca) return;
        url = marca.getAttribute('data-credito-url');
        cargar(false);
    });
})();
