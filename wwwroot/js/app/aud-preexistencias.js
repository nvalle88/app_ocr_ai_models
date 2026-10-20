// Preexistencias (caso y búsqueda): el mismo chip abre y cierra su detalle (aria-controls).
// Esc lo cierra y devuelve el foco al chip. Por delegación: sirve para varias fichas en la página.
(function () {
    function poner(chip, panel, abierto) {
        chip.setAttribute('aria-expanded', abierto ? 'true' : 'false');
        panel.hidden = !abierto;
    }
    function panelDe(chip) { return document.getElementById(chip.getAttribute('aria-controls')); }

    document.addEventListener('click', function (e) {
        var x = e.target.closest && e.target.closest('.aud-preex [data-panel-cerrar]');
        if (x) {
            var pan = x.closest('.aud-preex');
            var ch = document.querySelector('.aud-preex-chip[aria-controls="' + pan.id + '"]');
            if (ch) { poner(ch, pan, false); ch.focus(); } else pan.hidden = true;
            return;
        }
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

    // boton: la consulta la pidió el ↻ del chip; mientras tanto gira el propio ↻ (sin texto que parta el chip). El aviso
    // solo aparece si falla. Sin boton (la ficha vieja que se completa al abrir), «Validando con Armonix…» como siempre.
    function completarFicha(url, token, boton) {
        var lugar = document.querySelector('[data-preex-slot="chip"]');
        if (!lugar) return;
        var icono = boton && boton.querySelector('.fa');
        if (boton) {
            if (boton.getAttribute('aria-busy') === 'true') return;   // ya está consultando
            boton.setAttribute('aria-busy', 'true');
            if (icono) icono.classList.add('fa-spin');
            estado(lugar, null);                                       // quita un «No se pudo validar» anterior
        } else estado(lugar, 'cargando');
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
            estado(lugar, typeof e === 'string' ? e : 'armonix', function () { completarFicha(url, token, boton); });
        }).finally(function () {
            if (reloj) clearTimeout(reloj);
            if (boton) { boton.removeAttribute('aria-busy'); if (icono) icono.classList.remove('fa-spin'); }
        });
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
        if (b && token) completarFicha(b.getAttribute('data-preex-reconsultar'), token.value, b);
    });
})();
