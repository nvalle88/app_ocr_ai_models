// Historial del paciente en Armonix (12 meses): se pide EN SEGUNDO PLANO al abrir el caso. Mientras tanto, «Revisando el
// historial…»; al llegar, el chip en la ficha y el panel debajo, cerrado. El mismo chip lo abre y lo cierra; Escape lo cierra.
// Si el paciente no está identificado y el sobre no se liquidó, el servidor responde vacío (204) y no se muestra nada.
(function () {
    function poner(chip, panel, abierto) { chip.setAttribute('aria-expanded', abierto ? 'true' : 'false'); panel.hidden = !abierto; }
    function panelDe(chip) { return document.getElementById(chip.getAttribute('aria-controls')); }

    document.addEventListener('click', function (e) {
        if (!e.target.closest) return;
        var chip = e.target.closest('.aud-hist-chip[aria-controls]');
        var panel = chip && panelDe(chip);
        if (panel) { poner(chip, panel, panel.hidden); return; }
        var mas = e.target.closest('[data-hist-mas]');
        if (mas) {
            var abrir = mas.getAttribute('aria-expanded') !== 'true';
            var tabla = mas.previousElementSibling;
            if (tabla) tabla.querySelectorAll('tr.is-mas').forEach(function (tr) { tr.hidden = !abrir; });
            mas.setAttribute('aria-expanded', abrir ? 'true' : 'false');
            if (!mas.dataset.texto) mas.dataset.texto = mas.textContent;
            mas.textContent = abrir ? 'Ver menos' : mas.dataset.texto;
        }
    });
    // Los enlaces a Zendesk y a Armonix se abren en una VENTANA aparte (no en una pestaña), una por sistema: el siguiente
    // clic reusa la misma ventana y la trae al frente. Si el navegador bloquea la ventana, queda el comportamiento normal.
    document.addEventListener('click', function (e) {
        var a = e.target.closest ? e.target.closest('a[data-ventana]') : null;
        if (!a || e.ctrlKey || e.metaKey || e.shiftKey || e.button !== 0) return;
        var ancho = Math.min(1320, (screen.availWidth || 1400) - 60), alto = Math.min(900, (screen.availHeight || 900) - 60);
        var izq = (screen.availLeft || 0) + Math.max(0, ((screen.availWidth || ancho) - ancho) / 2);
        var arriba = (screen.availTop || 0) + Math.max(0, ((screen.availHeight || alto) - alto) / 2);
        var w = window.open(a.href, 'nexus-' + a.getAttribute('data-ventana'),
            'popup=yes,width=' + ancho + ',height=' + alto + ',left=' + Math.round(izq) + ',top=' + Math.round(arriba) + ',resizable=yes,scrollbars=yes');
        if (!w) return;
        e.preventDefault();
        try { w.opener = null; } catch (x) { /* otra página: ya no hay vínculo */ }
        try { w.focus(); } catch (x) { /* nada */ }
    });

    document.addEventListener('keydown', function (e) {
        if (e.key !== 'Escape' || !e.target.closest) return;
        var dentro = e.target.closest('.aud-hist');
        var chip = dentro ? document.querySelector('.aud-hist-chip[aria-controls="' + dentro.id + '"]') : e.target.closest('.aud-hist-chip[aria-controls]');
        var panel = chip && panelDe(chip);
        if (panel && !panel.hidden) { poner(chip, panel, false); chip.focus(); }
    });

    var MENSAJES = {
        cargando: { tono: 'muted', icono: 'fa-spinner fa-spin', texto: 'Revisando el historial del paciente…' },
        fallo:    { tono: 'warn', icono: 'fa-exclamation-triangle', texto: 'No se pudo leer el historial en Armonix', reintentar: true },
        sesion:   { tono: 'warn', icono: 'fa-exclamation-triangle', texto: 'Tu sesión venció: recarga la página' }
    };
    function estado(lugar, clave) {
        var viejo = lugar.querySelector('.aud-hist-estado');
        if (viejo) viejo.remove();
        var m = MENSAJES[clave];
        if (!m) return;
        var s = document.createElement('span');
        s.className = 'aud-hist-estado aud-chip-' + m.tono;
        s.setAttribute('role', 'status');
        s.innerHTML = '<i class="fa ' + m.icono + '" aria-hidden="true"></i> ';
        s.appendChild(document.createTextNode(m.texto));
        if (m.reintentar) {
            var b = document.createElement('button');
            b.type = 'button'; b.className = 'aud-hist-reintentar'; b.textContent = 'Reintentar';
            b.addEventListener('click', cargar);
            s.appendChild(document.createTextNode(' · '));
            s.appendChild(b);
        }
        lugar.appendChild(s);
    }

    var url = null;
    function cargar() {
        var lugar = document.querySelector('[data-hist-slot="chip"]');
        if (!lugar || !url) return;
        estado(lugar, 'cargando');
        var ctl = window.AbortController ? new AbortController() : null;
        var reloj = ctl ? setTimeout(function () { ctl.abort(); }, 45000) : null;
        fetch(url, { credentials: 'same-origin', signal: ctl ? ctl.signal : undefined, headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (r) {
                if (r.redirected) throw 'sesion';
                if (r.status === 204) return '';
                if (r.status !== 200) throw 'fallo';
                return r.text();
            }).then(function (html) {
                estado(lugar, null);
                if (!html) return;
                var t = document.createElement('template');
                t.innerHTML = html;
                ['chip', 'panel'].forEach(function (parte) {
                    var nuevo = t.content.querySelector('[data-hist="' + parte + '"]');
                    var destino = document.querySelector('[data-hist-slot="' + parte + '"]');
                    if (nuevo && destino) destino.innerHTML = nuevo.innerHTML;
                });
            }).catch(function (e) {
                estado(lugar, e === 'sesion' ? 'sesion' : 'fallo');
            }).finally(function () { if (reloj) clearTimeout(reloj); });
    }

    document.addEventListener('DOMContentLoaded', function () {
        var marca = document.querySelector('[data-historial-url]');
        if (!marca) return;
        url = marca.getAttribute('data-historial-url');
        cargar();
    });
})();
