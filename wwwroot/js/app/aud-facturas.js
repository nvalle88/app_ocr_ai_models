// «Validar facturas»: cada factura del sobre buscada en todos los reclamos de Armonix (por su clave y por número + RUC).
// · al abrir el caso, EN SEGUNDO PLANO como Quejas o Contratos: el chip ([data-fact-slot=chip]), el cajón al <body> y su
//   pestaña «Facturas» a la izquierda. Mientras busca, el chip lo dice; si falla, «Reintentar»;
// · en el cajón, «Buscar otra factura» (clave, o número + RUC) y «Quitar» la que se agregó por error: el servidor la guarda
//   en el caso y devuelve el cajón entero, que reemplaza al que había (sigue abierto).
// El cajón es el mismo .hp de aud-historial.js.
(function () {
    var ID = 'audFacturas';
    var marca = null;

    function token() { var t = document.querySelector('input[name=__RequestVerificationToken]'); return t ? t.value : ''; }

    function estado(lugar, clave, detalle) {
        var viejo = lugar.querySelector('.aud-visa-estado-carga');
        if (viejo) viejo.remove();
        var m = {
            cargando: { tono: 'muted', icono: 'fa-spinner fa-spin', texto: 'Buscando las facturas en Armonix…' },
            fallo:    { tono: 'warn', icono: 'fa-exclamation-triangle', texto: 'No se pudieron buscar las facturas', reintentar: true },
            sesion:   { tono: 'warn', icono: 'fa-exclamation-triangle', texto: 'Tu sesión venció: recarga la página' }
        }[clave];
        if (!m) return;
        var s = document.createElement('span');
        s.className = 'aud-visa-estado-carga aud-hist-estado aud-chip-' + m.tono;
        s.setAttribute('role', 'status');
        if (detalle) s.title = detalle;
        var i = document.createElement('i'); i.className = 'fa ' + m.icono; i.setAttribute('aria-hidden', 'true');
        s.appendChild(i); s.appendChild(document.createTextNode(' ' + m.texto));
        if (m.reintentar) {
            var b = document.createElement('button');
            b.type = 'button'; b.className = 'aud-hist-reintentar'; b.textContent = 'Reintentar';
            b.addEventListener('click', function () { cargar(); });
            s.appendChild(document.createTextNode(' · ')); s.appendChild(b);
        }
        lugar.appendChild(s);
    }

    // La pestaña lateral «Facturas»: el número es cuántas están en otro reclamo; ámbar si alguna se pagó antes.
    function pestanaLateral(hp) {
        var tabs = document.querySelector('.aud-tabs');
        var vieja = tabs && tabs.querySelector('.aud-reopen-fact');
        if (vieja) vieja.remove();
        if (!tabs || !hp) return;
        var b = document.createElement('button');
        b.type = 'button'; b.className = 'aud-reopen aud-reopen-fact is-visible';
        b.setAttribute('data-hist-abrir', ID); b.setAttribute('aria-controls', ID);
        b.setAttribute('aria-expanded', hp.classList.contains('is-abierto') ? 'true' : 'false');
        b.title = hp.getAttribute('data-fact-chip') || 'Validar facturas';
        var i = document.createElement('i'); i.className = 'fa fa-check-square-o'; i.setAttribute('aria-hidden', 'true');
        b.appendChild(i); b.appendChild(document.createTextNode(' Facturas'));
        var total = parseInt(hp.getAttribute('data-fact-con-otros') || '0', 10);
        if (total > 0) {
            var badge = document.createElement('span');
            badge.className = 'hp-tab-badge aud-visa-badge';
            if (hp.getAttribute('data-fact-alerta') !== '1') badge.style.background = 'var(--rc-circulo)';
            badge.textContent = String(total);
            badge.setAttribute('aria-label', total + (total === 1 ? ' factura en otro reclamo' : ' facturas en otros reclamos'));
            b.appendChild(badge);
        }
        tabs.appendChild(b);
    }

    // Pone el chip y el cajón que vinieron del servidor (el cajón sigue abierto si lo estaba).
    function pintar(html) {
        var lugar = document.querySelector('[data-fact-slot="chip"]');
        if (!lugar) return;
        lugar.innerHTML = '';
        var viejo = document.getElementById(ID);
        if (!html) { if (viejo) viejo.remove(); pestanaLateral(null); return; }
        var t = document.createElement('template');
        t.innerHTML = html;
        var chip = t.content.querySelector('[data-facturas="chip"]');
        var nuevo = t.content.querySelector('[data-facturas="panel"] > .hp');
        if (chip) lugar.innerHTML = chip.innerHTML;
        if (!nuevo) { if (viejo) viejo.remove(); pestanaLateral(null); return; }
        if (viejo) {
            if (viejo.classList.contains('is-abierto')) { nuevo.hidden = false; nuevo.classList.add('is-abierto'); nuevo.dataset.listo = '1'; }
            if (viejo.classList.contains('is-ancho')) nuevo.classList.add('is-ancho');
            viejo.replaceWith(nuevo);
        } else document.body.appendChild(nuevo);
        pestanaLateral(nuevo);
        document.querySelectorAll('[data-hist-abrir="' + ID + '"]').forEach(function (x) { x.setAttribute('aria-expanded', nuevo.classList.contains('is-abierto') ? 'true' : 'false'); });
        return nuevo;
    }

    // Cada respuesta que no es el cajón dice POR QUÉ (antes todo era «no se pudo buscar en Armonix», aunque fuera la página vieja
    // o el permiso). Armonix caído o lento ya no llega aquí: el servidor devuelve el cajón con el motivo.
    function respuesta(r) {
        if (r.redirected || r.status === 401) throw 'sesion';
        if (r.status === 204) return '';
        if (r.status === 200) return r.text();
        return r.text().catch(function () { return ''; }).then(function (t) {
            var txt = (t || '').replace(/<[^>]*>/g, ' ').replace(/\s+/g, ' ').trim().slice(0, 200);
            throw { motivo:
                r.status === 400 ? 'La página quedó vieja (el formulario venció): recarga la página y vuelve a intentar.' :
                r.status === 403 ? (txt || 'No tienes acceso a este caso.') :
                r.status === 404 ? 'No se encontró el caso.' :
                'El servidor respondió ' + r.status + (txt ? ': ' + txt : '') + '. Vuelve a intentar.' };
        });
    }
    function motivo(e) {
        if (e === 'sesion') return 'Tu sesión venció: recarga la página.';
        if (e && e.motivo) return e.motivo;
        if (e && e.name === 'AbortError') return 'La búsqueda tardó más de un minuto: vuelve a intentar.';
        return 'No hubo respuesta del servidor (¿se cortó la red?): vuelve a intentar.';
    }

    function cargar() {
        var lugar = document.querySelector('[data-fact-slot="chip"]');
        if (!lugar || !marca) return;
        lugar.innerHTML = ''; estado(lugar, 'cargando');
        var ctl = window.AbortController ? new AbortController() : null;
        var reloj = ctl ? setTimeout(function () { ctl.abort(); }, 60000) : null;
        fetch(marca.getAttribute('data-facturas-url'), { credentials: 'same-origin', signal: ctl ? ctl.signal : undefined, headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(respuesta)
            .then(pintar)
            .catch(function (e) { lugar.innerHTML = ''; estado(lugar, e === 'sesion' ? 'sesion' : 'fallo', motivo(e)); })
            .finally(function () { if (reloj) clearTimeout(reloj); });
    }

    // Agregar o quitar: el servidor guarda y devuelve el cajón entero.
    function enviar(url, datos, boton, hp) {
        if (boton.getAttribute('aria-busy') === 'true') return;
        boton.setAttribute('aria-busy', 'true');
        var texto = boton.innerHTML;
        boton.textContent = 'Buscando…';
        var fd = new FormData();
        fd.append('caseCode', marca.getAttribute('data-case'));
        Object.keys(datos).forEach(function (k) { fd.append(k, datos[k] || ''); });
        fetch(url, { method: 'POST', credentials: 'same-origin', body: fd, headers: { 'RequestVerificationToken': token(), 'X-Requested-With': 'XMLHttpRequest' } })
            .then(respuesta)
            .then(function (html) {
                var nuevo = pintar(html);
                var campo = nuevo && nuevo.querySelector(nuevo.querySelector('.vf-error') ? '[data-fact-form] input' : '.vf-btn');
                if (campo) campo.focus();
            })
            .catch(function (e) {
                boton.removeAttribute('aria-busy'); boton.innerHTML = texto;
                var f = hp.querySelector('[data-fact-form]');
                var p = f.querySelector('.vf-error') || f.appendChild(document.createElement('p'));
                p.className = 'vf-error'; p.setAttribute('role', 'alert');
                p.textContent = motivo(e);
            });
    }

    document.addEventListener('submit', function (e) {
        var f = e.target.closest ? e.target.closest('#' + ID + ' [data-fact-form]') : null;
        if (!f) return;
        e.preventDefault();
        enviar(marca.getAttribute('data-facturas-agregar'),
               { clave: f.elements.clave.value, numero: f.elements.numero.value, ruc: f.elements.ruc.value },
               f.querySelector('.vf-btn'), f.closest('.hp'));
    });

    document.addEventListener('click', function (e) {
        if (!e.target.closest) return;
        if (e.target.closest('#' + ID + ' [data-fact-reconsultar]')) { cargar(); return; }
        var q = e.target.closest('#' + ID + ' [data-fact-quitar]');
        if (q) enviar(marca.getAttribute('data-facturas-quitar'), { numero: q.getAttribute('data-numero'), ruc: q.getAttribute('data-ruc') }, q, q.closest('.hp'));
    });

    document.addEventListener('DOMContentLoaded', function () {
        marca = document.querySelector('[data-facturas-url]');
        if (marca) cargar();
    });
})();
