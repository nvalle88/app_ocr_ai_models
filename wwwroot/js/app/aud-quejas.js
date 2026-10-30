// Las quejas del cliente en Zendesk (por su cédula, la de su titular y su contrato). Se cargan por partes:
// · al abrir el caso, EN SEGUNDO PLANO como Contratos o Sobres anteriores: el chip ([data-quejas-slot=chip]), el cajón al <body>
//   y su pestaña «Quejas» a la izquierda. Mientras busca, el chip lo dice; si falla, «Reintentar». Sin quejas, el chip y el cajón lo dicen;
// · al abrir el cajón, queja por queja (de a 3): lo que pasó con cada una en Zendesk, con su «Buscando…» y su «Reintentar».
// El cajón es el mismo .hp de aud-historial.js.
(function () {
    var ID = 'audQuejas';
    var url = null;

    function estado(lugar, clave) {
        var viejo = lugar.querySelector('.aud-visa-estado-carga');
        if (viejo) viejo.remove();
        var m = {
            cargando: { tono: 'muted', icono: 'fa-spinner fa-spin', texto: 'Buscando quejas del cliente…' },
            fallo:    { tono: 'warn', icono: 'fa-exclamation-triangle', texto: 'No se pudieron buscar las quejas', reintentar: true },
            sinPaciente: { tono: 'muted', icono: 'fa-bullhorn', texto: 'Quejas: la ficha no tiene la cédula del paciente' },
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

    // La pestaña lateral «Quejas»: el número es cuántas hay; ámbar si alguna está abierta.
    function pestanaLateral(hp) {
        var tabs = document.querySelector('.aud-tabs');
        var vieja = tabs && tabs.querySelector('.aud-reopen-quejas');
        if (vieja) vieja.remove();
        if (!tabs || !hp) return;
        var b = document.createElement('button');
        b.type = 'button'; b.className = 'aud-reopen aud-reopen-quejas is-visible';
        b.setAttribute('data-hist-abrir', ID); b.setAttribute('aria-controls', ID);
        b.setAttribute('aria-expanded', hp.classList.contains('is-abierto') ? 'true' : 'false');
        b.title = hp.getAttribute('data-quejas-chip') || 'Quejas del cliente';
        var i = document.createElement('i'); i.className = 'fa fa-bullhorn'; i.setAttribute('aria-hidden', 'true');
        b.appendChild(i); b.appendChild(document.createTextNode(' Quejas'));
        var total = parseInt(hp.getAttribute('data-quejas-total') || '0', 10);
        if (total > 0) {
            var badge = document.createElement('span');
            badge.className = 'hp-tab-badge aud-visa-badge';
            if (hp.getAttribute('data-quejas-abiertas') === '0') badge.style.background = 'var(--rc-circulo)';
            badge.textContent = String(total);
            badge.setAttribute('aria-label', total + (total === 1 ? ' queja' : ' quejas'));
            b.appendChild(badge);
        }
        tabs.appendChild(b);
    }

    // ── Lo que pasó con cada queja (su ticket): al abrir el cajón, de a 3 ──
    function linea(el, clase, icono, texto, reintentar) {
        el.innerHTML = '';
        var p = document.createElement('p');
        p.className = clase;
        var i = document.createElement('i'); i.className = 'fa ' + icono; i.setAttribute('aria-hidden', 'true');
        p.appendChild(i); p.appendChild(document.createTextNode(' ' + texto));
        if (reintentar) {
            var b = document.createElement('button');
            b.type = 'button'; b.className = 'dp-zd-reintentar'; b.setAttribute('data-qj-reintentar', '');
            b.textContent = 'Reintentar';
            p.appendChild(document.createTextNode(' ')); p.appendChild(b);
        }
        el.appendChild(p);
    }
    function pedir(el, forzar) {
        el.setAttribute('data-estado', 'cargando');
        el.setAttribute('aria-busy', 'true');
        linea(el, 'dp-zd-cargando', 'fa-spinner fa-spin', 'Buscando en Zendesk lo que pasó con esta queja…');
        var ctl = window.AbortController ? new AbortController() : null;
        var reloj = ctl ? setTimeout(function () { ctl.abort(); }, 30000) : null;
        return fetch(el.getAttribute('data-qj-zd') + (forzar ? '&forzar=true' : ''), { credentials: 'same-origin', signal: ctl ? ctl.signal : undefined, headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (r) {
                if (r.redirected) throw 'sesion';
                if (r.status !== 200) throw 'fallo';
                return r.text();
            }).then(function (html) {
                el.setAttribute('data-estado', 'listo');
                el.innerHTML = html;
            }).catch(function (e) {
                el.setAttribute('data-estado', 'fallo');
                if (e === 'sesion') linea(el, 'dp-zd-fallo', 'fa-exclamation-triangle', 'Tu sesión venció: recarga la página.');
                else linea(el, 'dp-zd-fallo', 'fa-exclamation-triangle', 'No se pudo leer Zendesk para esta queja.', true);
            }).finally(function () {
                if (reloj) clearTimeout(reloj);
                el.removeAttribute('aria-busy');
            });
    }
    function detalles(hp) {
        if (!hp || hp.hidden) return;
        var cola = Array.prototype.slice.call(hp.querySelectorAll('[data-qj-zd]:not([data-estado])'));
        if (cola.length === 0) return;
        cola.forEach(function (el) { el.setAttribute('data-estado', 'en-cola'); linea(el, 'dp-zd-cargando', 'fa-spinner fa-spin', 'Buscando en Zendesk lo que pasó con esta queja…'); });
        var activos = 0;
        (function siguiente() {
            while (activos < 3 && cola.length) {
                activos++;
                pedir(cola.shift(), false).then(function () { activos--; siguiente(); });
            }
        })();
    }
    function vigilar(hp) {
        if (!window.MutationObserver || hp.dataset.vigilado) return;
        hp.dataset.vigilado = '1';
        new MutationObserver(function () { detalles(hp); }).observe(hp, { attributes: true, attributeFilter: ['hidden'] });
    }

    function cargar(forzar, boton) {
        var lugar = document.querySelector('[data-quejas-slot="chip"]');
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
                // Sin cédula no hay por qué buscar: se dice, no se oculta.
                if (!html) { if (viejo) viejo.remove(); pestanaLateral(null); estado(lugar, 'sinPaciente'); return; }
                var t = document.createElement('template');
                t.innerHTML = html;
                var chip = t.content.querySelector('[data-quejas="chip"]');
                var nuevo = t.content.querySelector('[data-quejas="panel"] > .hp');
                if (chip) lugar.innerHTML = chip.innerHTML;
                // Sin cajón (no debería pasar: sin quejas también llega uno que lo dice): si había uno de antes, se quita.
                if (!nuevo) { if (viejo) viejo.remove(); pestanaLateral(null); return; }
                if (viejo) {
                    if (viejo.classList.contains('is-abierto')) { nuevo.hidden = false; nuevo.classList.add('is-abierto'); nuevo.dataset.listo = '1'; }
                    if (viejo.classList.contains('is-ancho')) nuevo.classList.add('is-ancho');
                    viejo.replaceWith(nuevo);
                } else document.body.appendChild(nuevo);
                vigilar(nuevo);
                detalles(nuevo);
                pestanaLateral(nuevo);
                document.querySelectorAll('[data-hist-abrir="' + ID + '"]').forEach(function (x) { x.setAttribute('aria-expanded', nuevo.classList.contains('is-abierto') ? 'true' : 'false'); });
            }).catch(function (e) {
                if (!boton) { lugar.innerHTML = ''; estado(lugar, e === 'sesion' ? 'sesion' : 'fallo'); }
            }).finally(function () {
                if (reloj) clearTimeout(reloj);
                if (boton) { boton.removeAttribute('aria-busy'); var g = boton.querySelector('.fa'); if (g) g.classList.remove('fa-spin'); }
            });
    }

    document.addEventListener('click', function (e) {
        if (!e.target.closest) return;
        var b = e.target.closest('.hp-quejas [data-quejas-reconsultar]');
        if (b) { cargar(true, b); return; }
        var r = e.target.closest('.hp-quejas [data-qj-reintentar]');
        if (r) { var el = r.closest('[data-qj-zd]'); if (el && el.getAttribute('aria-busy') !== 'true') pedir(el, true); }
    });

    // «Ver completo»: los textos de Zendesk van enteros; los largos se muestran en 5 líneas y este botón los abre (o muestra la
    // nota entera bajo el renglón que se encontró). Lo registra el primero de los dos cajones que cargue (Sobres anteriores, Quejas).
    if (!window.__zdVerCompleto) {
        window.__zdVerCompleto = true;
        document.addEventListener('click', function (e) {
            var b = e.target.closest ? e.target.closest('[data-zd-ver]') : null;
            if (!b) return;
            var t = b.previousElementSibling;
            if (!t) return;
            var abrir = b.getAttribute('aria-expanded') !== 'true';
            if (t.hasAttribute('data-zd-oculto')) t.hidden = !abrir; else t.classList.toggle('is-abierto', abrir);
            b.setAttribute('aria-expanded', abrir ? 'true' : 'false');
            if (!b.getAttribute('data-zd-texto')) b.setAttribute('data-zd-texto', b.textContent);
            b.textContent = abrir ? 'Ver menos' : b.getAttribute('data-zd-texto');
        });
    }

    document.addEventListener('DOMContentLoaded', function () {
        var marca = document.querySelector('[data-quejas-url]');
        if (!marca) return;
        url = marca.getAttribute('data-quejas-url');
        cargar(false);
    });
})();
