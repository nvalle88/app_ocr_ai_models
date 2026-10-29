// Los documentos de los sobres anteriores del paciente (sus soportes de los últimos 90 días). Se piden EN SEGUNDO PLANO al abrir
// el caso ([data-docprevios-url]) y llegan como Contratos, Liquidaciones y el formulario de visaciones: el chip en la ficha
// ([data-docprev-slot=chip]), el cajón al <body> y su pestaña «Anteriores» a la izquierda. El cajón es el mismo .hp de
// aud-historial.js. El ↻ (chip y cajón) vuelve a leer sin lo guardado; si falla, «Reintentar». Si no hay nada, no se muestra.
(function () {
    var ID = 'audDocPrev';
    var url = null;

    function estado(lugar, clave) {
        var viejo = lugar.querySelector('.aud-visa-estado-carga');
        if (viejo) viejo.remove();
        var m = {
            cargando: { tono: 'muted', icono: 'fa-spinner fa-spin', texto: 'Buscando documentos de sobres anteriores…' },
            fallo:    { tono: 'warn', icono: 'fa-exclamation-triangle', texto: 'No se pudieron leer los sobres anteriores', reintentar: true },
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

    function conReconsultar(lugar) {
        var grupo = document.createElement('div');
        grupo.className = 'aud-hist-grupo';
        while (lugar.firstChild) grupo.appendChild(lugar.firstChild);
        var b = document.createElement('button');
        b.type = 'button'; b.className = 'aud-hist-reconsultar-btn';
        b.title = 'Volver a consultar los sobres anteriores'; b.setAttribute('aria-label', 'Volver a consultar los sobres anteriores');
        var i = document.createElement('i'); i.className = 'fa fa-refresh'; i.setAttribute('aria-hidden', 'true');
        b.appendChild(i);
        b.addEventListener('click', function () { cargar(true, b); });
        grupo.appendChild(b);
        lugar.appendChild(grupo);
    }

    // La pestaña lateral «Anteriores»: el número es cuántos soportes hay; ámbar si alguno es de un sobre del mismo diagnóstico.
    function pestanaLateral(hp) {
        var tabs = document.querySelector('.aud-tabs');
        var vieja = tabs && tabs.querySelector('.aud-reopen-docprev');
        if (vieja) vieja.remove();
        if (!tabs || !hp) return;
        var b = document.createElement('button');
        b.type = 'button'; b.className = 'aud-reopen aud-reopen-docprev is-visible';   // su propia clase: aud-visacion.js reemplaza «.aud-reopen-visa»
        b.setAttribute('data-hist-abrir', ID); b.setAttribute('aria-controls', ID);
        b.setAttribute('aria-expanded', hp.classList.contains('is-abierto') ? 'true' : 'false');
        b.title = hp.getAttribute('data-docprev-chip') || 'Documentos de sobres anteriores';
        var i = document.createElement('i'); i.className = 'fa fa-folder-open-o'; i.setAttribute('aria-hidden', 'true');
        b.appendChild(i); b.appendChild(document.createTextNode(' Anteriores'));
        var total = parseInt(hp.getAttribute('data-docprev-total') || '0', 10);
        if (total > 0) {
            var badge = document.createElement('span');
            badge.className = 'hp-tab-badge aud-visa-badge';
            if (hp.getAttribute('data-docprev-mismo') === '0') badge.style.background = 'var(--rc-circulo)';
            badge.textContent = String(total);
            badge.setAttribute('aria-label', total + (total === 1 ? ' soporte' : ' soportes') + ' de sobres anteriores');
            b.appendChild(badge);
        }
        tabs.appendChild(b);
    }

    function portadas(hp) {
        if (!hp || hp.hidden || !window.StPdfViewer || !StPdfViewer.portada) return;
        hp.querySelectorAll('[data-visa-portada]:not([data-hecha])').forEach(function (el) {
            el.setAttribute('data-hecha', '1');
            StPdfViewer.portada(el.getAttribute('data-visa-portada'), 96).then(function (img) {
                if (!img) return;
                el.style.backgroundImage = 'url("' + img + '")';
                el.classList.add('is-lista');
            });
        });
    }
    function vigilar(hp) {
        if (!window.MutationObserver || hp.dataset.vigilado) return;
        hp.dataset.vigilado = '1';
        new MutationObserver(function () { portadas(hp); }).observe(hp, { attributes: true, attributeFilter: ['hidden'] });
    }

    function cargar(forzar, boton) {
        var lugar = document.querySelector('[data-docprev-slot="chip"]');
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
                if (!html) { if (viejo) viejo.remove(); pestanaLateral(null); return; }
                var t = document.createElement('template');
                t.innerHTML = html;
                var chip = t.content.querySelector('[data-docprev="chip"]');
                var nuevo = t.content.querySelector('[data-docprev="panel"] > .hp');
                if (chip) { lugar.innerHTML = chip.innerHTML; conReconsultar(lugar); }
                if (!nuevo) return;
                if (viejo) {
                    if (viejo.classList.contains('is-abierto')) { nuevo.hidden = false; nuevo.classList.add('is-abierto'); nuevo.dataset.listo = '1'; }
                    if (viejo.classList.contains('is-ancho')) nuevo.classList.add('is-ancho');
                    viejo.replaceWith(nuevo);
                } else document.body.appendChild(nuevo);
                vigilar(nuevo);
                portadas(nuevo);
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
        var b = e.target.closest ? e.target.closest('.hp-docprev [data-docprev-reconsultar]') : null;
        if (b) cargar(true, b);
    });

    document.addEventListener('DOMContentLoaded', function () {
        var marca = document.querySelector('[data-docprevios-url]');
        if (!marca) return;
        url = marca.getAttribute('data-docprevios-url');
        cargar(false);
    });
})();
