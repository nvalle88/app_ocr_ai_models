// Preexistencias (caso y búsqueda): el mismo chip abre y cierra su detalle (aria-controls).
// Esc lo cierra y devuelve el foco al chip. Por delegación: sirve para varias fichas en la página.
(function () {
    function poner(chip, panel, abierto) {
        chip.setAttribute('aria-expanded', abierto ? 'true' : 'false');
        panel.hidden = !abierto;
    }
    function panelDe(chip) { return document.getElementById(chip.getAttribute('aria-controls')); }

    document.addEventListener('click', function (e) {
        var chip = e.target.closest && e.target.closest('.aud-preex-chip[aria-controls]');
        var panel = chip && panelDe(chip);
        if (panel) poner(chip, panel, panel.hidden);
    });
    document.addEventListener('keydown', function (e) {
        if (e.key !== 'Escape' || !e.target.closest) return;
        var dentro = e.target.closest('.aud-preex');
        var chip = dentro ? document.querySelector('.aud-preex-chip[aria-controls="' + dentro.id + '"]')
                          : e.target.closest('.aud-preex-chip[aria-controls]');
        var panel = chip && panelDe(chip);
        if (panel && !panel.hidden) { poner(chip, panel, false); chip.focus(); }
    });

    // Ficha sin el detalle de las preexistencias: se completa EN SEGUNDO PLANO (consulta Armonix por la VPN) y, al
    // llegar, se cambian el chip y el detalle. Mientras tanto el auditor ve «Validando con Armonix…»; si falla, ve que
    // NO se validó y puede reintentar. El caso nunca espera por esto.
    var MENSAJES = {
        cargando: { tono: 'muted', icono: 'fa-spinner fa-spin', texto: 'Validando con Armonix…' },
        armonix:  { tono: 'warn', icono: 'fa-exclamation-triangle', texto: 'No se pudo validar con Armonix', reintentar: true },
        sesion:   { tono: 'warn', icono: 'fa-exclamation-triangle', texto: 'Tu sesión venció: recarga la página' },
        cambio:   { tono: 'warn', icono: 'fa-exclamation-triangle', texto: 'La ficha cambió: recarga el caso' }
    };

    function estado(lugar, clave, reintentar) {
        var viejo = lugar.querySelector('.aud-preex-estado');
        if (viejo) viejo.remove();
        var m = MENSAJES[clave];
        if (!m) return;
        var s = document.createElement('span');
        s.className = 'aud-preex-estado aud-chip-' + m.tono;
        s.setAttribute('role', 'status');
        s.innerHTML = '<i class="fa ' + m.icono + '" aria-hidden="true"></i> ';
        s.appendChild(document.createTextNode(m.texto));
        if (m.reintentar) {
            var b = document.createElement('button');
            b.type = 'button';
            b.className = 'aud-preex-reintentar';
            b.textContent = 'Reintentar';
            b.addEventListener('click', reintentar);
            s.appendChild(document.createTextNode(' · '));
            s.appendChild(b);
        }
        lugar.appendChild(s);
    }

    function completarFicha(url, token) {
        var lugar = document.querySelector('[data-preex-slot="chip"]');
        if (!lugar) return;
        estado(lugar, 'cargando');
        var ctl = window.AbortController ? new AbortController() : null;
        var reloj = ctl ? setTimeout(function () { ctl.abort(); }, 75000) : null;   // el servidor corta a los 60 s
        fetch(url, {
            method: 'POST', credentials: 'same-origin', signal: ctl ? ctl.signal : undefined,
            headers: { 'RequestVerificationToken': token, 'X-Requested-With': 'XMLHttpRequest' }
        }).then(function (r) {
            if (r.redirected) throw 'sesion';            // sin sesión el servidor manda al ingreso
            if (r.status === 204) return null;           // nada que mostrar
            if (r.status === 409) throw 'cambio';
            if (r.status !== 200) throw 'armonix';       // 503: Armonix o la VPN no respondieron
            return r.text();
        }).then(function (html) {
            if (!html) { estado(lugar, null); return; }
            var t = document.createElement('template');
            t.innerHTML = html;
            ['chip', 'panel'].forEach(function (parte) {
                var nuevo = t.content.querySelector('[data-preex="' + parte + '"]');
                var destino = document.querySelector('[data-preex-slot="' + parte + '"]');
                if (nuevo && destino) destino.innerHTML = nuevo.innerHTML;   // reemplaza también el «Validando…»
            });
        }).catch(function (e) {
            estado(lugar, typeof e === 'string' ? e : 'armonix', function () { completarFicha(url, token); });
        }).finally(function () { if (reloj) clearTimeout(reloj); });
    }

    document.addEventListener('DOMContentLoaded', function () {
        var marca = document.querySelector('[data-ficha-actualizar]');
        var token = document.querySelector('input[name=__RequestVerificationToken]');
        if (marca && token) completarFicha(marca.getAttribute('data-ficha-actualizar'), token.value);
    });

    // «Volver a consultar en Armonix» (junto al chip): las mismas preexistencias, leídas de nuevo, sin recargar el caso.
    document.addEventListener('click', function (e) {
        var b = e.target.closest && e.target.closest('[data-preex-reconsultar]');
        var token = document.querySelector('input[name=__RequestVerificationToken]');
        if (b && token) completarFicha(b.getAttribute('data-preex-reconsultar'), token.value);
    });
})();
