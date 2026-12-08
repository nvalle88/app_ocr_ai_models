// «Pregúntale a Nexus»: el chat del asesor en la ficha del cliente. Al abrirlo trae la conversación de esta atención; cada
// pregunta va al servidor (que responde con lo que muestran los cajones y el ticket que se atiende) y la respuesta llega como
// HTML ya escapado por Razor. Enter pregunta, Mayús+Enter salta de línea, Esc cierra.
(function () {
    'use strict';
    var panel = document.querySelector('[data-ach]'), fab = document.querySelector('[data-ach-abrir]');
    if (!panel || !fab) return;
    var hilo = panel.querySelector('[data-ach-hilo]'), intro = panel.querySelector('[data-ach-intro]');
    var form = panel.querySelector('[data-ach-form]'), campo = form.querySelector('textarea'), enviar = form.querySelector('[type=submit]');
    var cargada = false, ocupado = false;

    function token() { var t = form.querySelector('input[name="__RequestVerificationToken"]'); return t ? t.value : ''; }
    function alFinal() { hilo.scrollTop = hilo.scrollHeight; }
    function ajustar() { campo.style.height = 'auto'; campo.style.height = Math.min(campo.scrollHeight, 140) + 'px'; }

    function abrir() {
        panel.hidden = false;
        fab.setAttribute('aria-expanded', 'true');
        document.body.classList.add('ach-abierto');
        setTimeout(function () { campo.focus(); }, 30);
        if (cargada) return;
        cargada = true;
        fetch(panel.getAttribute('data-ach-turnos'), { credentials: 'same-origin', headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (r) { return r.ok ? r.text() : ''; })
            .then(function (html) {
                if (!html || !html.trim()) return;
                var div = document.createElement('div');
                div.className = 'ach-antes';
                div.innerHTML = html;
                hilo.insertBefore(div, intro.nextSibling);
                intro.classList.add('is-corta');
                alFinal();
            })
            .catch(function () { cargada = false; });
    }
    function cerrar() {
        panel.hidden = true;
        fab.setAttribute('aria-expanded', 'false');
        document.body.classList.remove('ach-abierto');
        fab.focus();
    }

    function burbujaYo(texto) {
        var d = document.createElement('div'), p = document.createElement('p'), t = document.createElement('time');
        d.className = 'ach-msj is-yo';
        p.textContent = texto;
        var ahora = new Date();
        t.textContent = ('0' + ahora.getHours()).slice(-2) + ':' + ('0' + ahora.getMinutes()).slice(-2);
        d.appendChild(p); d.appendChild(t);
        hilo.appendChild(d);
        return d;
    }
    function pensando() {
        var d = document.createElement('div');
        d.className = 'ach-msj is-ia is-pensando';
        d.setAttribute('aria-label', 'Nexus está revisando la ficha');
        d.innerHTML = '<span class="ach-av" aria-hidden="true"><svg viewBox="0 0 24 24"><path fill="currentColor" d="M12 2l1.9 5.6L19.5 9.5l-5.6 1.9L12 17l-1.9-5.6L4.5 9.5l5.6-1.9z"/></svg></span>'
                    + '<div class="ach-cuerpo"><span class="ach-puntos"><i></i><i></i><i></i></span><small>Revisando la ficha y el ticket…</small></div>';
        hilo.appendChild(d);
        return d;
    }
    function falla(texto, pregunta) {
        var d = document.createElement('div'), p = document.createElement('p'), b = document.createElement('button');
        d.className = 'ach-msj is-falla';
        p.textContent = texto;
        b.type = 'button';
        b.textContent = 'Volver a preguntar';
        b.addEventListener('click', function () { d.remove(); preguntar(pregunta, true); });
        d.appendChild(p); d.appendChild(b);
        hilo.appendChild(d);
    }

    function preguntar(texto, reintento) {
        texto = (texto || '').trim();
        if (!texto || ocupado) return;
        ocupado = true;
        enviar.disabled = true;
        intro.classList.add('is-corta');
        if (!reintento) burbujaYo(texto);
        var espera = pensando();
        alFinal();
        var cuerpo = new URLSearchParams();
        cuerpo.append('texto', texto);
        fetch(panel.getAttribute('data-ach-preguntar'), {
            method: 'POST', credentials: 'same-origin', body: cuerpo,
            headers: { 'X-Requested-With': 'XMLHttpRequest', 'RequestVerificationToken': token() }
        }).then(function (r) {
            if (r.redirected) throw new Error('Tu sesión venció: recarga la página.');
            return r.text().then(function (t) {
                if (!r.ok) throw new Error(t && t.length < 200 ? t : 'No se pudo responder.');
                return t;
            });
        }).then(function (html) {
            espera.remove();
            var div = document.createElement('div');
            div.innerHTML = html;
            while (div.firstChild) hilo.appendChild(div.firstChild);
            alFinal();
        }).catch(function (e) {
            espera.remove();
            falla(e.message || 'No se pudo responder.', texto);
            alFinal();
        }).then(function () {
            ocupado = false;
            enviar.disabled = false;
            campo.focus();
        });
    }

    fab.addEventListener('click', function () { if (panel.hidden) abrir(); else cerrar(); });
    panel.querySelector('[data-ach-cerrar]').addEventListener('click', cerrar);
    document.addEventListener('keydown', function (e) { if (e.key === 'Escape' && !panel.hidden && panel.contains(document.activeElement)) cerrar(); });
    form.addEventListener('submit', function (e) {
        e.preventDefault();
        var t = campo.value;
        campo.value = '';
        ajustar();
        preguntar(t);
    });
    campo.addEventListener('input', ajustar);
    campo.addEventListener('keydown', function (e) {
        if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); form.requestSubmit ? form.requestSubmit() : form.dispatchEvent(new Event('submit')); }
    });
    hilo.addEventListener('click', function (e) {
        var sug = e.target.closest('[data-ach-sug]');
        if (sug) { preguntar(sug.textContent); return; }
        // «Verificar en…» abre el cajón (lo hace su propio script con este mismo clic): el chat se recoge para dejarlo ver;
        // la conversación queda y vuelve con el botón.
        if (e.target.closest('.ach-ir')) { setTimeout(function () { panel.hidden = true; fab.setAttribute('aria-expanded', 'false'); document.body.classList.remove('ach-abierto'); }, 0); return; }
        var cop = e.target.closest('[data-ach-copiar]');
        if (cop) {
            var cuerpo = cop.closest('.ach-cuerpo'), copia = cuerpo.cloneNode(true), pie = copia.querySelector('footer');
            if (pie) pie.remove();
            copiar(copia.innerText.trim(), cop);
        }
    });

    function copiar(texto, boton) {
        if (!navigator.clipboard) return;
        navigator.clipboard.writeText(texto).then(function () {
            boton.classList.add('is-copiado');
            setTimeout(function () { boton.classList.remove('is-copiado'); }, 1600);
        }).catch(function () { });
    }
    window.atnCopiar = copiar;
})();
