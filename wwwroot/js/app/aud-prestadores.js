// Prestadores del caso (SRI, nuestra base, ARCSA, ACESS): se verifican EN SEGUNDO PLANO al abrir el caso.
// Mientras tanto se ve «Verificando prestadores…»; al llegar, el chip y el detalle; si falla, «Reintentar».
// El mismo chip abre y cierra el detalle; «Volver a consultar ahora» fuerza la consulta en línea.
(function () {
    function poner(chip, panel, abierto) { chip.setAttribute('aria-expanded', abierto ? 'true' : 'false'); panel.hidden = !abierto; }
    function panelDe(chip) { return document.getElementById(chip.getAttribute('aria-controls')); }

    document.addEventListener('click', function (e) {
        if (!e.target.closest) return;
        var x = e.target.closest('.aud-prest [data-panel-cerrar]');
        if (x) {
            var pan = x.closest('.aud-prest');
            var ch = document.querySelector('.aud-prest-chip[aria-controls="' + pan.id + '"]');
            if (ch) { poner(ch, pan, false); ch.focus(); } else pan.hidden = true;
            return;
        }
        var chip = e.target.closest('.aud-prest-chip[aria-controls]');
        var panel = chip && panelDe(chip);
        if (panel) { poner(chip, panel, panel.hidden); return; }
        if (e.target.closest('[data-prest-reconsultar]')) verificar(true);
    });
    document.addEventListener('keydown', function (e) {
        if (e.key !== 'Escape' || !e.target.closest) return;
        var dentro = e.target.closest('.aud-prest');
        var chip = dentro ? document.querySelector('.aud-prest-chip[aria-controls="' + dentro.id + '"]') : e.target.closest('.aud-prest-chip[aria-controls]');
        var panel = chip && panelDe(chip);
        if (panel && !panel.hidden) { poner(chip, panel, false); chip.focus(); }
    });

    var MENSAJES = {
        cargando: { tono: 'muted', icono: 'fa-spinner fa-spin', texto: 'Verificando prestadores…' },
        fallo:    { tono: 'warn', icono: 'fa-exclamation-triangle', texto: 'No se pudo verificar a los prestadores', reintentar: true },
        sesion:   { tono: 'warn', icono: 'fa-exclamation-triangle', texto: 'Tu sesión venció: recarga la página' }
    };
    function estado(lugar, clave) {
        var viejo = lugar.querySelector('.aud-prest-estado');
        if (viejo) viejo.remove();
        var m = MENSAJES[clave];
        if (!m) return;
        var s = document.createElement('span');
        s.className = 'aud-prest-estado aud-chip-' + m.tono;
        s.setAttribute('role', 'status');
        s.innerHTML = '<i class="fa ' + m.icono + '" aria-hidden="true"></i> ';
        s.appendChild(document.createTextNode(m.texto));
        if (m.reintentar) {
            var b = document.createElement('button');
            b.type = 'button'; b.className = 'aud-prest-reintentar'; b.textContent = 'Reintentar';
            b.addEventListener('click', function () { verificar(false); });
            s.appendChild(document.createTextNode(' · '));
            s.appendChild(b);
        }
        lugar.appendChild(s);
    }

    // El ↻ al final del chip (un <div>: un <span> lo volvería otro chip con «.aud-ficha-chips span»).
    function conReconsultar(lugar) {
        if (!lugar.querySelector('.aud-prest-chip')) return;
        var pieza = document.createElement('div');
        pieza.className = 'aud-prest-pieza';
        while (lugar.firstChild) pieza.appendChild(lugar.firstChild);
        var b = document.createElement('button');
        b.type = 'button'; b.className = 'aud-prest-reconsultar-btn'; b.setAttribute('data-prest-reconsultar', '');
        b.title = 'Volver a verificar a los prestadores'; b.setAttribute('aria-label', 'Volver a verificar a los prestadores');
        var i = document.createElement('i'); i.className = 'fa fa-refresh'; i.setAttribute('aria-hidden', 'true');
        b.appendChild(i); pieza.appendChild(b); lugar.appendChild(pieza);
    }

    var url = null, token = null;
    function verificar(forzar) {
        var lugar = document.querySelector('[data-prest-slot="chip"]');
        if (!lugar || !url) return;
        var gira = forzar && lugar.querySelector('.aud-prest-reconsultar-btn');
        if (gira) {
            if (gira.getAttribute('aria-busy') === 'true') return;   // ya está consultando
            gira.setAttribute('aria-busy', 'true');
            var gi = gira.querySelector('.fa'); if (gi) gi.classList.add('fa-spin');
        } else estado(lugar, 'cargando');
        var ctl = window.AbortController ? new AbortController() : null;
        var reloj = ctl ? setTimeout(function () { ctl.abort(); }, 90000) : null;
        fetch(url + (forzar ? '&forzar=true' : ''), {
            method: 'POST', credentials: 'same-origin', signal: ctl ? ctl.signal : undefined,
            headers: { 'RequestVerificationToken': token, 'X-Requested-With': 'XMLHttpRequest' }
        }).then(function (r) {
            if (r.redirected) throw 'sesion';
            if (r.status !== 200) throw 'fallo';
            return r.text();
        }).then(function (html) {
            var t = document.createElement('template');
            t.innerHTML = html;
            ['chip', 'panel'].forEach(function (parte) {
                var nuevo = t.content.querySelector('[data-prest="' + parte + '"]');
                var destino = document.querySelector('[data-prest-slot="' + parte + '"]');
                if (nuevo && destino) destino.innerHTML = nuevo.innerHTML;   // reemplaza también el «Verificando…»
                if (nuevo && destino && parte === 'chip') conReconsultar(destino);
            });
            if (forzar) { var chip = document.querySelector('.aud-prest-chip[aria-controls]'); var p = chip && panelDe(chip); if (p) poner(chip, p, true); }
        }).catch(function (e) {
            estado(lugar, e === 'sesion' ? 'sesion' : 'fallo');
        }).finally(function () {
            if (reloj) clearTimeout(reloj);
            if (gira) { gira.removeAttribute('aria-busy'); var g = gira.querySelector('.fa'); if (g) g.classList.remove('fa-spin'); }
        });
    }

    document.addEventListener('DOMContentLoaded', function () {
        var marca = document.querySelector('[data-prestadores-url]');
        var tok = document.querySelector('input[name=__RequestVerificationToken]');
        if (!marca || !tok) return;
        url = marca.getAttribute('data-prestadores-url'); token = tok.value;
        verificar(false);
    });
})();
