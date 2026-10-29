// El formulario de visaciones: lo que el paciente declaró al contratar (arriba la del contrato del caso; debajo, las de otros
// contratos suyos). Se pide EN SEGUNDO PLANO al abrir el caso
// ([data-visacion-url]) y llega como Contratos y Liquidaciones: el chip va en la ficha ([data-visa-slot=chip]), el cajón al
// <body> y su pestaña «Visación» a la izquierda. El cajón es el mismo .hp de aud-historial.js (lo abren el chip y la pestaña,
// lo cierran la X y Escape). El ↻ (en el chip y en el cajón) vuelve a leer sin lo guardado; si falla, «Reintentar». Si no hay
// nada (ni tablas ni ticket de visación), no se muestra nada.
(function () {
    var ID = 'audVisacion';
    var MENSAJES = {
        cargando: { tono: 'muted', icono: 'fa-spinner fa-spin', texto: 'Leyendo el formulario de visaciones…' },
        fallo:    { tono: 'warn', icono: 'fa-exclamation-triangle', texto: 'No se pudo leer el formulario de visaciones', reintentar: true },
        sesion:   { tono: 'warn', icono: 'fa-exclamation-triangle', texto: 'Tu sesión venció: recarga la página' }
    };
    var url = null;

    function estado(lugar, clave) {
        var viejo = lugar.querySelector('.aud-visa-estado-carga');
        if (viejo) viejo.remove();
        var m = MENSAJES[clave];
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

    // El ↻ es el extremo derecho del mismo chip (como en Contratos y Liquidaciones).
    function conReconsultar(lugar) {
        var grupo = document.createElement('div');
        grupo.className = 'aud-hist-grupo';
        while (lugar.firstChild) grupo.appendChild(lugar.firstChild);
        var b = document.createElement('button');
        b.type = 'button'; b.className = 'aud-hist-reconsultar-btn';
        b.title = 'Volver a leer el formulario de visaciones'; b.setAttribute('aria-label', 'Volver a leer el formulario de visaciones');
        var i = document.createElement('i'); i.className = 'fa fa-refresh'; i.setAttribute('aria-hidden', 'true');
        b.appendChild(i);
        b.addEventListener('click', function () { cargar(true, b); });
        grupo.appendChild(b);
        lugar.appendChild(grupo);
    }

    // La pestaña lateral «Visación»: el número es en cuántas preguntas dijo «sí» el paciente; ámbar si hay algo que mirar
    // (dijo que sí, no está en la declaración o la familia declaró y él no).
    function pestanaLateral(hp) {
        var tabs = document.querySelector('.aud-tabs');
        var vieja = tabs && tabs.querySelector('.aud-reopen-visa');
        if (vieja) vieja.remove();
        if (!tabs || !hp) return;
        var b = document.createElement('button');
        b.type = 'button'; b.className = 'aud-reopen aud-reopen-visa is-visible';
        b.setAttribute('data-hist-abrir', ID); b.setAttribute('aria-controls', ID);
        b.setAttribute('aria-expanded', hp.classList.contains('is-abierto') ? 'true' : 'false');
        b.title = hp.getAttribute('data-visa-chip') || 'Formulario de visaciones';
        var i = document.createElement('i'); i.className = 'fa fa-file-text-o'; i.setAttribute('aria-hidden', 'true');
        b.appendChild(i); b.appendChild(document.createTextNode(' Visación'));
        var si = parseInt(hp.getAttribute('data-visa-si') || '0', 10);
        var aviso = hp.getAttribute('data-visa-aviso') === '1';
        if (si > 0 || aviso) {
            var badge = document.createElement('span');
            badge.className = 'hp-tab-badge aud-visa-badge';
            badge.textContent = si > 0 ? String(si) : '!';
            badge.setAttribute('aria-label', si > 0 ? 'El paciente declaró en ' + si + (si === 1 ? ' pregunta' : ' preguntas') : 'Hay algo que mirar');
            b.appendChild(badge);
        }
        tabs.appendChild(b);
    }

    function cargar(forzar, boton) {
        var lugar = document.querySelector('[data-visa-slot="chip"]');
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
                var chip = t.content.querySelector('[data-visa="chip"]');
                var nuevo = t.content.querySelector('[data-visa="panel"] > .hp');
                if (chip) { lugar.innerHTML = chip.innerHTML; conReconsultar(lugar); }
                if (!nuevo) { if (viejo) viejo.remove(); pestanaLateral(null); return; }   // «no se encontró»: solo el chip
                // Al volver a consultar con el cajón abierto, el nuevo queda abierto y con el mismo ancho.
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

    // ── Dentro del cajón: el ↻ de la cabecera vuelve a leer (el cajón queda abierto); «Ver la declaración completa» de una de
    //    otro contrato abre y cierra su detalle ──
    document.addEventListener('click', function (e) {
        if (!e.target.closest) return;
        var b = e.target.closest('.hp-visa [data-visa-reconsultar]');
        if (b) { cargar(true, b); return; }
        var a = e.target.closest('.hp-visa [data-vs-abrir]');
        var det = a && document.getElementById(a.getAttribute('data-vs-abrir'));
        if (!det) return;
        det.hidden = !det.hidden;
        a.setAttribute('aria-expanded', det.hidden ? 'false' : 'true');
        a.firstChild.textContent = det.hidden ? 'Ver la declaración completa ' : 'Ocultar la declaración completa ';
    });

    // Las miniaturas de la declaración firmada: la primera hoja, pintada cuando el cajón se abre por primera vez. StPdfViewer la
    // deja en su caché, así que abrirla después en el visor del caso es inmediato.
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

    document.addEventListener('DOMContentLoaded', function () {
        var marca = document.querySelector('[data-visacion-url]');
        if (!marca) return;
        url = marca.getAttribute('data-visacion-url');
        cargar(false);
    });
})();
