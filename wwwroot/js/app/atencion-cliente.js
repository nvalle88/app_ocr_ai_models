// Atención al cliente — la ficha del cliente.
// La tarjeta, sus fichas y los cajones laterales los ponen los scripts de Auditoría de Casos (aud-contratos.js,
// aud-visacion.js, aud-docprevios.js, aud-quejas.js, aud-credito-farmacia.js, aud-historial.js). Aquí, lo propio de la pantalla:
//   · el visor de documentos, a la IZQUIERDA de la ficha (como en el caso): lo abre cualquier documento de un cajón
//     (.js-verfuente, con data-url y data-nombre) y el cajón, que está a la derecha, sigue abierto;
//   · «ver otro contrato» y «abrir la ficha de otra persona del contrato» (select[data-atn-ir]: su valor es la dirección).
(function () {
    'use strict';
    var split = document.getElementById('atnSplit'), panel = document.getElementById('atnVisor');
    if (!split || !panel) return;

    // La ficha completa del contrato: se pide al abrir y se pone dentro de la tarjeta; sus insignias (VIP…) van a la esquina.
    var slot = document.querySelector('[data-atn-ficha-plan]');
    function fichaPlan(forzar) {
        if (!slot) return;
        fetch(slot.getAttribute('data-atn-ficha-plan') + (forzar ? '&forzar=true' : ''), { credentials: 'same-origin', headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (r) { if (r.status === 204) return ''; if (!r.ok) throw new Error('HTTP ' + r.status); return r.text(); })
            .then(function (html) {
                slot.innerHTML = html;   // vista Razor de Nexus, escapada en el servidor
                var ins = slot.querySelector('[data-atn-insignias]'), esquina = document.querySelector('.aud-ficha-estado');
                if (ins && esquina) { esquina.querySelectorAll('[data-atn-insignias]').forEach(function (x) { x.remove(); }); esquina.appendChild(ins); }
                // El disco «¿puede usar su plan?» va arriba del plan, en su lugar del riel.
                var v = slot.querySelector('[data-atn-veredicto-src]'), lugar = document.querySelector('[data-atn-veredicto]');
                if (v && lugar) { lugar.innerHTML = ''; lugar.appendChild(v); } else if (lugar) lugar.innerHTML = '';
            })
            .catch(function () {
                slot.innerHTML = '';
                var lugar = document.querySelector('[data-atn-veredicto]');
                if (lugar) lugar.innerHTML = '';
                var p = document.createElement('p'); p.className = 'atf-cargando is-fallo';
                p.textContent = 'No se pudieron traer los deducibles, terapias y exclusiones. ';
                var b = document.createElement('button'); b.type = 'button'; b.className = 'aud-hist-reintentar'; b.textContent = 'Reintentar';
                b.addEventListener('click', function () { slot.innerHTML = '<p class="atf-cargando">Volviendo a consultar…</p>'; fichaPlan(true); });
                p.appendChild(b); slot.appendChild(p);
            });
    }
    fichaPlan(false);

    // Cómo contactarlo: va en el riel, debajo del nombre. Si Armonix no responde, «Reintentar».
    var cto = document.querySelector('[data-atn-contacto]');
    function contacto(forzar) {
        if (!cto) return;
        fetch(cto.getAttribute('data-atn-contacto') + (forzar ? '&forzar=true' : ''), { credentials: 'same-origin', headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (r) { if (r.redirected) throw new Error('sesion'); if (!r.ok) throw new Error('HTTP ' + r.status); return r.text(); })
            .then(function (html) { cto.innerHTML = html; })   // vista Razor de Nexus, escapada en el servidor
            .catch(function (e) {
                cto.innerHTML = '';
                var t = document.createElement('p'); t.className = 'fx-r-tit'; t.textContent = 'Cómo contactarlo'; cto.appendChild(t);
                var p = document.createElement('p'); p.className = 'atf-cargando is-fallo';
                p.textContent = e.message === 'sesion' ? 'Tu sesión venció: recarga la página.' : 'Armonix no respondió. ';
                if (e.message !== 'sesion') {
                    var b = document.createElement('button'); b.type = 'button'; b.className = 'aud-hist-reintentar'; b.textContent = 'Reintentar';
                    b.addEventListener('click', function () { p.textContent = 'Volviendo a consultar…'; contacto(true); });
                    p.appendChild(b);
                }
                cto.appendChild(p);
            });
    }
    contacto(false);
    document.addEventListener('click', function (ev) {
        var b = ev.target.closest && ev.target.closest('[data-atn-cto-todo]');
        if (b) b.closest('.fx-cto').classList.add('is-todo');
    });

    document.addEventListener('change', function (ev) {
        var s = ev.target.closest ? ev.target.closest('select[data-atn-ir]') : null;
        if (s && s.value) window.location.assign(s.value);
    });

    var host = document.getElementById('atnVisorHost'), titulo = document.getElementById('atnVisorTit'), nueva = document.getElementById('atnVisorNueva');
    var visor = null, origen = null;

    function quitarMarca() {
        document.querySelectorAll('.js-verfuente.is-active').forEach(function (x) { x.classList.remove('is-active'); });
    }
    function cerrar() {
        if (!split.classList.contains('con-visor')) return;
        split.classList.remove('con-visor');
        panel.setAttribute('aria-hidden', 'true');
        quitarMarca();
        if (origen && origen.isConnected) origen.focus();
    }

    document.addEventListener('click', function (ev) {
        var f = ev.target.closest ? ev.target.closest('.js-verfuente') : null;
        var url = f && f.getAttribute('data-url');
        if (!url) return;
        ev.preventDefault();
        var nombre = f.getAttribute('data-nombre') || 'documento.pdf';
        if (!window.StPdfViewer) { window.open(url, '_blank', 'noopener'); return; }
        var yaAbierto = split.classList.contains('con-visor');
        origen = f;
        split.classList.add('con-visor');
        panel.setAttribute('aria-hidden', 'false');
        if (!yaAbierto) setTimeout(marcarAncho, 0);
        titulo.textContent = nombre;
        nueva.href = url;
        quitarMarca();
        f.classList.add('is-active');
        // Un cajón en modo ancho taparía el visor, que va a la izquierda: vuelve a su ancho normal.
        document.querySelectorAll('.hp.is-abierto.is-ancho').forEach(function (h) { h.classList.remove('is-ancho'); });
        if (!visor) { host.innerHTML = ''; visor = StPdfViewer.create(host, {}); }
        // Recién abierto, el panel todavía no tiene su ancho: se espera un momento antes de maquetar el documento.
        setTimeout(function () { visor.abrir({ url: url, nombre: nombre }); }, yaAbierto ? 0 : 80);
    });

    document.getElementById('atnVisorCerrar').addEventListener('click', cerrar);

    // El ancho del documento: la barra entre el documento y la ficha se arrastra (o se mueve con las flechas) y «Agrandar» lo
    // lleva al máximo. A la ficha le quedan al menos FICHA_MIN px. El ancho elegido se recuerda en este navegador.
    var asa = document.getElementById('atnVisorAsa'), bAncho = document.getElementById('atnVisorAncho');
    var FICHA_MIN = 340, VISOR_MIN = 360, CLAVE = 'atn-visor-ancho', anchoAntes = null;
    function maximo() { return Math.max(VISOR_MIN, split.clientWidth - FICHA_MIN); }
    function reajustar() { window.dispatchEvent(new Event('resize')); }   // st-pdf-viewer vuelve a ajustar el documento al ancho
    function marcarAncho() {
        var grande = split.classList.contains('con-ancho') && panel.getBoundingClientRect().width >= maximo() - 4;
        if (!bAncho) return;
        bAncho.setAttribute('aria-pressed', grande ? 'true' : 'false');
        bAncho.title = grande ? 'Volver al ancho de antes' : 'Agrandar el documento';
        bAncho.setAttribute('aria-label', bAncho.title);
        bAncho.querySelector('.fa').className = 'fa ' + (grande ? 'fa-compress' : 'fa-expand');
    }
    function ponerAncho(px, guardar) {
        if (px == null) {
            split.classList.remove('con-ancho'); split.style.removeProperty('--atn-vw');
            try { localStorage.removeItem(CLAVE); } catch (e) { }
        } else {
            px = Math.round(Math.min(maximo(), Math.max(VISOR_MIN, px)));
            split.classList.add('con-ancho'); split.style.setProperty('--atn-vw', px + 'px');
            if (guardar) try { localStorage.setItem(CLAVE, String(px)); } catch (e) { }
        }
        if (asa) asa.setAttribute('aria-valuenow', String(Math.round(panel.getBoundingClientRect().width)));
        marcarAncho();
    }
    try { var guardado = parseInt(localStorage.getItem(CLAVE), 10); if (guardado > 0) ponerAncho(guardado, false); } catch (e) { }
    if (asa) {
        asa.addEventListener('pointerdown', function (ev) {
            if (ev.button !== 0) return;
            ev.preventDefault();
            asa.setPointerCapture(ev.pointerId);
            split.classList.add('is-moviendo');
            var izq = panel.getBoundingClientRect().left;
            function mover(e) { ponerAncho(e.clientX - izq, false); }
            function soltar() {
                asa.removeEventListener('pointermove', mover); asa.removeEventListener('pointerup', soltar); asa.removeEventListener('pointercancel', soltar);
                split.classList.remove('is-moviendo');
                ponerAncho(panel.getBoundingClientRect().width, true);
                anchoAntes = null;
                reajustar();
            }
            asa.addEventListener('pointermove', mover); asa.addEventListener('pointerup', soltar); asa.addEventListener('pointercancel', soltar);
        });
        asa.addEventListener('dblclick', function () { ponerAncho(null); anchoAntes = null; reajustar(); });
        asa.addEventListener('keydown', function (ev) {
            var paso = ev.shiftKey ? 120 : 40, w = panel.getBoundingClientRect().width;
            if (ev.key === 'ArrowLeft') w -= paso; else if (ev.key === 'ArrowRight') w += paso; else if (ev.key === 'Home') w = VISOR_MIN;
            else if (ev.key === 'End') w = maximo(); else return;
            ev.preventDefault();
            ponerAncho(w, true); reajustar();
        });
    }
    if (bAncho) bAncho.addEventListener('click', function () {
        if (bAncho.getAttribute('aria-pressed') === 'true') {
            if (anchoAntes) ponerAncho(anchoAntes, true); else ponerAncho(null);
            anchoAntes = null;
        } else {
            anchoAntes = split.classList.contains('con-ancho') ? panel.getBoundingClientRect().width : null;
            ponerAncho(maximo(), true);
        }
        reajustar();
    });
    // Si la ventana se achica, el ancho elegido no deja a la ficha sin lugar.
    window.addEventListener('resize', function () {
        if (split.classList.contains('con-ancho') && panel.getBoundingClientRect().width > maximo()) ponerAncho(maximo(), false);
        else marcarAncho();
    });
    // Esc cierra primero el cajón abierto (aud-historial.js) y el visor solo si no había ninguno: un Esc, una cosa. No se
    // puede mirar «¿hay un cajón abierto?» al llegar la tecla, porque el cajón puede haberse cerrado un instante antes con ese
    // mismo Esc; por eso se anota cuándo se cerró el último cajón y se decide cuando ya corrieron todos.
    var cierreCajon = 0;
    if (window.MutationObserver) {
        new MutationObserver(function (cambios) {
            cambios.forEach(function (m) {
                var el = m.target;
                if (el.classList && el.classList.contains('hp') && !el.classList.contains('is-abierto') && (m.oldValue || '').indexOf('is-abierto') >= 0)
                    cierreCajon = Date.now();
            });
        }).observe(document.body, { subtree: true, attributes: true, attributeFilter: ['class'], attributeOldValue: true });
    }
    document.addEventListener('keydown', function (ev) {
        if (ev.key !== 'Escape') return;
        setTimeout(function () {
            if (!document.querySelector('.hp.is-abierto') && Date.now() - cierreCajon > 150) cerrar();
        }, 0);
    });
})();

// La historia con Saludsa muestra los últimos hechos; «ver todo» trae los anteriores.
document.addEventListener('click', function (e) {
    var b = e.target.closest && e.target.closest('[data-atn-hist-todo]');
    if (b) b.closest('.atx-hist').classList.add('is-todo');
});

// El índice de la ficha («Todo lo suyo, por tema»): cada chip —los propios y los de Auditoría, que llegan cuando llegan— se
// muestra como una fila con su nombre y, debajo, lo que cuenta. El nombre lo da su lugar (data-atx-nombre); lo que cuenta es el
// texto del chip sin repetir el nombre. Solo cambia cómo se ve: el botón, su cajón y su pestaña siguen siendo los mismos.
(function () {
    'use strict';
    var indice = document.querySelector('[data-atx-indice]');
    if (!indice || !window.MutationObserver) return;
    function plano(t) { return (t || '').toLowerCase().normalize('NFD').replace(/[̀-ͯ]/g, ''); }
    function fila(lugar) {
        // El chip que no abre nada («no se encontró la visación») también es una pieza: con su nombre y lo que dice, sin cajón.
        var b = lugar.querySelector('button[aria-controls]') || lugar.querySelector('.aud-visa-chip.is-vacio');
        if (!b || b.hasAttribute('data-atx-fila')) return;
        b.setAttribute('data-atx-fila', '1');
        b.classList.add('atx-pieza');
        var nombre = lugar.getAttribute('data-atx-nombre') || '', texto = '', preex = b.classList.contains('aud-preex-chip');
        if (preex) texto = (b.getAttribute('title') || '').split(' · clic')[0];
        [].slice.call(b.childNodes).forEach(function (n) {
            if (n.nodeType !== 3) return;
            if (!preex) texto += n.nodeValue;
            b.removeChild(n);
        });
        texto = texto.replace(/\s+/g, ' ').trim();
        var i = texto.indexOf(': ');
        if (i > 0 && i < 45) texto = texto.slice(i + 2);
        else if (plano(texto).indexOf(plano(nombre)) === 0) texto = texto.slice(nombre.length).replace(/^[\s:·]+/, '');
        var n = document.createElement('span'), v = document.createElement('span');
        n.className = 'atx-fn'; n.textContent = nombre;
        v.className = 'atx-fv'; v.textContent = texto;
        var primero = b.querySelector('.fa');
        b.insertBefore(v, primero ? primero.nextSibling : b.firstChild);
        b.insertBefore(n, v);
    }
    function todas() { indice.querySelectorAll('[data-atx-nombre]').forEach(fila); }
    new MutationObserver(todas).observe(indice, { childList: true, subtree: true });
    todas();
})();

// «ver cuáles» de las preexistencias y exclusiones: abre el cajón propio de Atención (con el buscador «¿le cubren este
// diagnóstico?»); si todavía no llegó, el de las preexistencias del índice.
document.addEventListener('click', function (e) {
    if (!(e.target.closest && e.target.closest('[data-atp-ver]'))) return;
    var chip = document.querySelector('[data-hist-abrir="atnExclusiones"]') || document.querySelector('[data-atx-indice] .aud-preex-chip');
    if (chip) chip.click();
});

// «Resumen para la llamada» (IA): solo cuando el asesor lo pide, porque cada resumen consume el modelo. Mientras llega se dice;
// el resultado (vista Razor, escapada en el servidor) queda arriba de las señales. «Rehacer» lo pide de nuevo.
(function () {
    'use strict';
    var boton = document.querySelector('[data-atn-resumen]'), caja = document.querySelector('[data-atn-resumen-res]');
    if (!boton || !caja) return;
    function aviso(clase, icono, texto) {
        caja.innerHTML = '';
        var p = document.createElement('p'), i = document.createElement('i');
        p.className = clase;
        i.className = 'fa ' + icono;
        i.setAttribute('aria-hidden', 'true');
        p.appendChild(i);
        p.appendChild(document.createTextNode(' ' + texto));
        caja.appendChild(p);
        // Mientras piensa: el esqueleto de los temas que van a llegar.
        if (clase === 'atr-espera') for (var n = 0; n < 3; n++) { var l = document.createElement('span'); l.className = 'atr-linea'; caja.appendChild(l); }
        caja.classList.toggle('is-esperando', clase === 'atr-espera');
    }
    function pedir(forzar) {
        if (boton.getAttribute('aria-busy') === 'true') return;
        var token = document.querySelector('input[name="__RequestVerificationToken"]');
        boton.setAttribute('aria-busy', 'true');
        boton.disabled = true;
        caja.hidden = false;
        aviso('atr-espera', 'fa-spinner fa-spin', 'La IA está leyendo la ficha y sus cajones: tarda unos segundos…');
        fetch(boton.getAttribute('data-atn-resumen') + (forzar ? '&forzar=true' : ''), {
            method: 'POST', credentials: 'same-origin',
            headers: { 'X-Requested-With': 'XMLHttpRequest', 'RequestVerificationToken': token ? token.value : '' }
        }).then(function (r) {
            if (r.redirected) throw new Error('Tu sesión venció: recarga la página.');
            return r.text().then(function (t) {
                if (!r.ok) throw new Error(r.status === 403 || r.status === 502 || r.status === 503 ? (t && t.length < 200 ? t : 'La IA no respondió.') : 'No se pudo armar el resumen.');
                return t;
            });
        }).then(function (html) {
            caja.classList.remove('is-esperando');
            caja.innerHTML = html;
            boton.hidden = true;
        }).catch(function (e) {
            aviso('atr-falta', 'fa-exclamation-triangle', e.message || 'No se pudo armar el resumen.');
        }).then(function () {
            boton.removeAttribute('aria-busy');
            boton.disabled = false;
        });
    }
    boton.addEventListener('click', function () { pedir(false); });
    // Si ya se armó (en esta ficha, hace menos de 12 horas), se muestra solo al abrir: no se vuelve a pedir a la IA.
    var guardado = boton.getAttribute('data-atn-resumen-guardado');
    if (guardado) fetch(guardado, { credentials: 'same-origin', headers: { 'X-Requested-With': 'XMLHttpRequest' } })
        .then(function (r) { return r.status === 200 ? r.text() : ''; })
        .then(function (html) { if (html && caja.hidden) { caja.innerHTML = html; caja.hidden = false; boton.hidden = true; } })
        .catch(function () { });
    caja.addEventListener('click', function (e) {
        if (e.target.closest && e.target.closest('[data-atn-resumen-otra]')) { boton.hidden = false; pedir(true); }
    });
})();

// El número de cada pieza del mosaico: el mismo de su pestaña lateral (que la arma el script de cada cajón y aquí no se
// muestra). Sin pestaña con número, el primero que dice la pieza («12 hallazgos»). Rojo/ámbar si la pestaña avisa algo.
(function () {
    'use strict';
    var tabs = document.querySelector('.aud-tabs'), indice = document.querySelector('[data-atx-indice]');
    if (!indice || !window.MutationObserver) return;
    function numeros() {
        indice.querySelectorAll('button[aria-controls]').forEach(function (b) {
            var id = b.getAttribute('aria-controls'), tab = tabs && tabs.querySelector('[aria-controls="' + id + '"], [data-hist-abrir="' + id + '"]');
            var badge = tab && tab.querySelector('.hp-tab-badge, .aud-visa-badge, [class*="badge"]');
            var valor = b.querySelector('.atx-fv'), n = badge ? badge.textContent.trim() : '';
            if (!n && valor) { var m = /^\s*(\d[\d.]*)/.exec(valor.textContent); n = m ? m[1] : ''; }
            var tono = !badge ? '' : /is-bad/.test(badge.className) ? ' is-bad' : /is-aviso/.test(badge.className) || (/aud-visa-badge/.test(badge.className) && !/is-quieto/.test(badge.className) && tab.hasAttribute('data-atn-pestana')) ? ' is-aviso' : '';
            var span = b.querySelector('.fx-num');
            if (!n) { if (span) span.remove(); return; }
            if (!span) { span = document.createElement('span'); b.appendChild(span); }
            if (span.textContent !== n) span.textContent = n;
            if (span.className !== 'fx-num' + tono) span.className = 'fx-num' + tono;
            // «83 · 10 negadas» → «10 negadas»: el número ya está grande.
            if (valor && !valor.hasAttribute('data-sin-num')) {
                var t = valor.textContent, q = new RegExp('^\\s*' + n.replace('.', '\\.') + '\\s*·\\s*');
                if (q.test(t)) { valor.textContent = t.replace(q, ''); valor.setAttribute('data-sin-num', '1'); }
            }
        });
    }
    var obs = new MutationObserver(function () { obs.disconnect(); numeros(); mirar(); });
    function mirar() {
        obs.observe(indice, { childList: true, subtree: true, characterData: true });
        if (tabs) obs.observe(tabs, { childList: true, subtree: true, characterData: true });
    }
    numeros(); mirar();
})();


// Los tickets de Zendesk. En «Iniciar atención» ([data-atn-llamada] + data-atn-ficha) se listan los de la persona para elegir
// cuál se atiende; en la ficha ([data-atn-atencion]) va solo el que se atiende. Cada ticket se trae completo al abrirlo
// (campos, conversación interna y pública, documentos). Todo es HTML de vistas Razor de Nexus, escapado en el servidor; cada
// parte tiene su «Reintentar» si Zendesk no responde y su botón para volver a leer.
(function () {
    'use strict';
    var CAB = { credentials: 'same-origin', headers: { 'X-Requested-With': 'XMLHttpRequest' } };
    function falla(el, texto, otraVez) {
        el.innerHTML = '';
        var p = document.createElement('p'); p.className = 'fx-ll-error';
        p.textContent = texto + ' ';
        var b = document.createElement('button'); b.type = 'button'; b.className = 'aud-hist-reintentar'; b.textContent = 'Reintentar';
        b.addEventListener('click', otraVez);
        p.appendChild(b); el.appendChild(p);
    }
    function ticket(det, forzar) {
        var cuerpo = det.querySelector('[data-atn-tk-cuerpo]');
        if (!cuerpo) return;
        det.setAttribute('data-cargado', '1');
        cuerpo.innerHTML = '<p class="fx-ll-carga"><i class="fa fa-circle-o-notch fa-spin" aria-hidden="true"></i> Trayendo el ticket completo de Zendesk…</p>';
        fetch(det.getAttribute('data-atn-tk') + (forzar ? '&forzar=true' : ''), CAB)
            .then(function (r) { if (!r.ok) throw new Error('HTTP ' + r.status); return r.text(); })
            .then(function (html) { cuerpo.innerHTML = html; })
            .catch(function () { falla(cuerpo, 'Zendesk no respondió: no se pudo leer este ticket.', function () { ticket(det, true); }); });
    }
    function cargar(slot, url, forzar) {
        fetch(url + (forzar ? '&forzar=true' : ''), CAB)
            .then(function (r) { if (r.status === 204) return ''; if (!r.ok) throw new Error('HTTP ' + r.status); return r.text(); })
            .then(function (html) {
                slot.innerHTML = html;
                slot.querySelectorAll('details[data-atn-tk][open]').forEach(function (d) { ticket(d, false); });
            })
            .catch(function () {
                falla(slot, 'Zendesk no respondió: no se pudieron leer los tickets.', function () {
                    slot.innerHTML = '<p class="fx-ll-carga">Volviendo a consultar…</p>'; cargar(slot, url, true);
                });
            });
    }
    var lista = document.querySelector('[data-atn-llamada]'), atencion = document.querySelector('[data-atn-atencion]');
    if (lista) cargar(lista, lista.getAttribute('data-atn-llamada'), false);
    if (atencion) cargar(atencion, atencion.getAttribute('data-atn-atencion'), false);

    // Abrir un ticket lo trae (una vez).
    document.addEventListener('toggle', function (ev) {
        var d = ev.target;
        if (d.matches && d.matches('details[data-atn-tk]') && d.open && !d.getAttribute('data-cargado')) ticket(d, false);
    }, true);
    document.addEventListener('click', function (ev) {
        var t = ev.target;
        if (!t.closest) return;
        if (t.closest('[data-atn-llamada-refrescar]') && lista) { t.closest('button').querySelector('.fa').classList.add('fa-spin'); cargar(lista, lista.getAttribute('data-atn-llamada'), true); return; }
        var r = t.closest('[data-atn-tk-refrescar]');
        if (r) { ticket(r.closest('details[data-atn-tk]'), true); return; }
        if (t.closest('[data-atn-tk-mas]')) { document.querySelectorAll('.fx-tk.is-mas').forEach(function (x) { x.classList.remove('is-mas'); }); t.closest('button').remove(); return; }
        var v = t.closest('[data-atn-cm-ver]');
        if (v) { var txt = v.previousElementSibling; var abierto = txt.classList.toggle('is-abierto'); v.textContent = abierto ? 'Ver menos' : 'Ver completo'; return; }
        var a = t.closest('[data-atn-atender]');
        if (a) {
            // Atender: se abre la ficha de análisis atada a ese ticket (es la atención).
            var base = lista && lista.getAttribute('data-atn-ficha');
            var u = new URL(base || window.location.href, window.location.origin);
            u.searchParams.set('ticket', a.getAttribute('data-atn-atender'));
            window.location.assign(u.toString());
        }
    });
})();


// Un ticket que nombra a otro («Requerimiento #9764618»): el número abre ese ticket. Si está en la lista de la pantalla, se abre
// ahí; si no, en un panel al costado (el servidor solo lo muestra si es de esta persona).
(function () {
    'use strict';
    var panel = null;
    function cerrar() { if (panel) { panel.remove(); panel = null; } }
    function abrirPanel(id, base) {
        cerrar();
        panel = document.createElement('div');
        panel.className = 'fx-tkv';
        panel.setAttribute('role', 'dialog');
        panel.setAttribute('aria-label', 'Ticket #' + id);
        var cab = document.createElement('header');
        var h = document.createElement('b'); h.textContent = 'Ticket #' + id;
        var x = document.createElement('button'); x.type = 'button'; x.className = 'fx-tkv-x'; x.setAttribute('aria-label', 'Cerrar'); x.textContent = '×';
        x.addEventListener('click', cerrar);
        cab.appendChild(h); cab.appendChild(x);
        // Un <details> abierto: así los botones del ticket (volver a leer, ver completo, atender) funcionan igual que en la lista.
        var det = document.createElement('details');
        det.open = true;
        det.setAttribute('data-atn-tk', base + (base.indexOf('?') >= 0 ? '&' : '?') + 'id=' + id);
        det.setAttribute('data-cargado', '1');
        var oculto = document.createElement('summary'); oculto.hidden = true; det.appendChild(oculto);   // sin él, el navegador escribe «Details»
        var cuerpo = document.createElement('div'); cuerpo.setAttribute('data-atn-tk-cuerpo', '');
        cuerpo.innerHTML = '<p class="fx-ll-carga"><i class="fa fa-circle-o-notch fa-spin" aria-hidden="true"></i> Trayendo el ticket #' + id + ' de Zendesk…</p>';
        det.appendChild(cuerpo);
        panel.appendChild(cab); panel.appendChild(det);
        document.body.appendChild(panel);
        fetch(det.getAttribute('data-atn-tk'), { credentials: 'same-origin', headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (r) {
                if (r.status === 404) throw new Error('ajeno');
                if (!r.ok) throw new Error('falla');
                return r.text();
            })
            .then(function (html) { cuerpo.innerHTML = html; })   // vista Razor de Nexus, escapada en el servidor
            .catch(function (e) {
                cuerpo.innerHTML = '';
                var p = document.createElement('p'); p.className = 'fx-ll-error';
                p.textContent = e.message === 'ajeno' ? 'El ticket #' + id + ' no es de esta persona: no se muestra aquí.' : 'Zendesk no respondió: no se pudo leer el ticket #' + id + '.';
                cuerpo.appendChild(p);
            });
    }
    document.addEventListener('click', function (ev) {
        var b = ev.target.closest ? ev.target.closest('[data-atn-ver-tk]') : null;
        if (!b) return;
        ev.preventDefault(); ev.stopPropagation();
        var id = b.getAttribute('data-atn-ver-tk');
        var enLista = document.querySelector('.fx-tk[data-tk-id="' + id + '"]');
        if (enLista && !enLista.closest('.fx-tkv')) {
            cerrar();
            enLista.classList.remove('is-mas');
            if (!enLista.open) enLista.querySelector('summary').click();
            enLista.scrollIntoView({ behavior: 'smooth', block: 'start' });
            enLista.classList.add('is-senalado');
            setTimeout(function () { enLista.classList.remove('is-senalado'); }, 1600);
            return;
        }
        var base = b.closest('[data-atn-tk-base]') || document.querySelector('[data-atn-tk-base]');
        if (base) abrirPanel(id, base.getAttribute('data-atn-tk-base'));
    }, true);
    document.addEventListener('keydown', function (ev) { if (ev.key === 'Escape' && panel) cerrar(); });
})();


// Las preexistencias, cuando la ficha salió sin esperar a Armonix: se piden aparte y cada parte va a su lugar (el chip al
// mosaico y el panel abajo); si Armonix no responde, «Reintentar».
(function () {
    'use strict';
    var chip = document.querySelector('[data-atn-preex]');
    if (!chip) return;
    function pedir() {
        fetch(chip.getAttribute('data-atn-preex'), { credentials: 'same-origin', headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (r) { if (r.status === 204) return ''; if (!r.ok) throw new Error('HTTP ' + r.status); return r.text(); })
            .then(function (html) {
                if (!html) { chip.remove(); return; }
                var t = document.createElement('template');
                t.innerHTML = html;   // vista Razor de Nexus, escapada en el servidor
                var c = t.content.querySelector('[data-parte=chip]'), p = t.content.querySelector('[data-parte=panel]');
                chip.innerHTML = c ? c.innerHTML : '';
                chip.removeAttribute('data-atn-preex');
                var panel = document.querySelector('[data-preex-slot=panel]');
                if (panel && p) panel.innerHTML = p.innerHTML;
            })
            .catch(function () {
                chip.innerHTML = '';
                var s = document.createElement('span'); s.className = 'aud-visa-estado-carga aud-chip-warn';
                s.textContent = 'Preexistencias: Armonix no respondió ';
                var b = document.createElement('button'); b.type = 'button'; b.className = 'aud-hist-reintentar'; b.textContent = 'Reintentar';
                b.addEventListener('click', function () { chip.innerHTML = '<span class="aud-visa-estado-carga aud-chip-muted">Leyendo sus preexistencias…</span>'; pedir(); });
                s.appendChild(b); chip.appendChild(s);
            });
    }
    pedir();
})();
document.addEventListener('click', function (e) {
    // Los botones de la barra de la atención (cambiar, cerrar) no abren ni cierran el detalle del ticket.
    var n = e.target.closest && e.target.closest('[data-atn-no-abrir]');
    if (n && n.tagName === 'FORM') e.stopPropagation();
    // Leer los datos de la llamada o el recorrido de tickets tampoco abre el detalle (sus botones hacen lo suyo).
    var d = e.target.closest && e.target.closest('.fx-at-banda, .fx-at-rec');
    if (d && !e.target.closest('button, a')) e.preventDefault();
}, true);

// ══ La consola (dic-2026) ══
// · El reloj de la atención: cuánto lleva abierta («12 min», «1 h 05»), cada 20 segundos.
// · «Copiar» la frase sugerida del resumen y «Verificar en el ticket» desde el chat (abre la barra del ticket).
// · El mosaico separa lo que tiene algo de lo que está vacío: las piezas «sin …» bajan al final, chicas y en gris.
(function () {
    'use strict';
    function reloj() {
        document.querySelectorAll('[data-atn-desde]').forEach(function (el) {
            var desde = Date.parse(el.getAttribute('data-atn-desde'));
            if (isNaN(desde)) return;
            var min = Math.max(0, Math.floor((Date.now() - desde) / 60000));
            var txt = min < 1 ? 'recién' : min < 60 ? min + ' min' : Math.floor(min / 60) + ' h ' + ('0' + (min % 60)).slice(-2);
            // Solo si cambió: escribir el mismo texto también es una mutación (y el observador de abajo volvería a llamar).
            if (el.textContent !== txt) el.textContent = txt;
            var vivo = el.closest('.fx-at-vivo');
            if (vivo && vivo.classList.contains('is-larga') !== (min >= 20)) vivo.classList.toggle('is-larga', min >= 20);
        });
    }
    reloj();
    setInterval(reloj, 20000);
    // La barra de la atención llega después (se pide aparte): el reloj arranca cuando aparece, una sola vez por llegada.
    var slot = document.querySelector('[data-atn-atencion]');
    if (slot) new MutationObserver(function (ms) {
        if (ms.some(function (m) { return Array.prototype.some.call(m.addedNodes, function (n) { return n.nodeType === 1 && (n.matches('[data-atn-desde], .fx-at') || n.querySelector && n.querySelector('[data-atn-desde]')); }); })) reloj();
    }).observe(slot, { childList: true, subtree: true });

    // Un dato del ticket (grabación, Samy, celular) al portapapeles, para buscarlo en la central.
    document.addEventListener('click', function (e) {
        var b = e.target.closest && e.target.closest('[data-atn-copiar]');
        if (!b || !navigator.clipboard) return;
        e.preventDefault();
        navigator.clipboard.writeText(b.getAttribute('data-atn-copiar')).then(function () {
            b.classList.add('is-copiado');
            setTimeout(function () { b.classList.remove('is-copiado'); }, 1400);
        }).catch(function () { });
    });

    document.addEventListener('click', function (e) {
        var c = e.target.closest && e.target.closest('[data-atr-copiar]');
        if (c) {
            var frase = c.closest('.atr-decir').querySelector('[data-atr-frase]');
            if (frase && navigator.clipboard) navigator.clipboard.writeText(frase.innerText.trim()).then(function () {
                c.classList.add('is-copiado');
                c.querySelector('span').textContent = 'Copiado';
                setTimeout(function () { c.classList.remove('is-copiado'); c.querySelector('span').textContent = 'Copiar'; }, 1600);
            }).catch(function () { });
            return;
        }
        var t = e.target.closest && e.target.closest('[data-atn-ver-mi-ticket]');
        if (t) {
            var tk = document.querySelector('.fx-at-tk');
            if (!tk) return;
            if (!tk.open) tk.querySelector('summary').click();
            tk.scrollIntoView({ behavior: 'smooth', block: 'start' });
        }
    });

    var todo = document.querySelector('.fx-todo');
    if (todo) {
        var vacio = /^\s*(sin |no tiene|ninguna?\b|no hay|no se encontr)/i;
        var marcar = function () {
            Array.prototype.forEach.call(todo.children, function (pieza) {
                var fv = pieza.querySelector('.atx-fv');
                var cargando = pieza.querySelector('.aud-visa-estado-carga, .aud-hist-estado');
                var es = !!fv && !cargando && vacio.test(fv.textContent);
                // «· doble cobertura hoy»: en la pieza va en su propia línea, sin el punto de unión.
                var extra = pieza.querySelector('button[aria-controls] > b');
                if (extra && /^\s*·\s*/.test(extra.textContent)) { var limpio = extra.textContent.replace(/^\s*·\s*/, ''); extra.textContent = limpio.charAt(0).toUpperCase() + limpio.slice(1); }
                if (pieza.classList.contains('is-vacio') !== es) pieza.classList.toggle('is-vacio', es);
            });
        };
        marcar();
        new MutationObserver(marcar).observe(todo, { childList: true, subtree: true, characterData: true });
    }

    // Las columnas (7-dic-2026): el ancho del riel y de la derecha se cambia arrastrando su separador o con las flechas del
    // teclado; doble clic vuelve al de siempre. Queda guardado en este navegador para las fichas siguientes. Con las tres
    // columnas, la ficha ocupa el alto de la ventana y cada columna baja por su cuenta (el CSS usa --fx-alto).
    (function columnas() {
        var fx = document.querySelector('.fx');
        if (!fx) return;
        var CLAVE = 'nexus.atencion.columnas', LIM = { riel: [240, 560], der: [240, 680] }, MIN_CENTRO = 420, PASO = 24;
        var anchos = {};
        try { anchos = JSON.parse(localStorage.getItem(CLAVE) || '{}') || {}; } catch (e) { anchos = {}; }
        var col = function (cual) { return fx.querySelector(cual === 'riel' ? '.fx-riel' : '.fx-der'); };
        var sepDe = function (cual) { return fx.querySelector('[data-fx-sep="' + cual + '"]'); };
        var visible = function (el) { return !!el && getComputedStyle(el).display !== 'none'; };
        function poner(cual, px) {
            if (px) fx.style.setProperty('--fx-' + cual, px + 'px'); else fx.style.removeProperty('--fx-' + cual);
            var s = sepDe(cual), c = col(cual);
            if (s && c) { s.setAttribute('aria-valuemin', LIM[cual][0]); s.setAttribute('aria-valuemax', LIM[cual][1]); s.setAttribute('aria-valuenow', Math.round(c.getBoundingClientRect().width)); }
        }
        function guardar() { try { localStorage.setItem(CLAVE, JSON.stringify(anchos)); } catch (e) { /* sin almacenamiento: vale para esta ficha */ } }
        function fijar(cual, px) {
            var otro = cual === 'riel' ? 'der' : 'riel';
            // El centro nunca queda más angosto que MIN_CENTRO; la otra columna cuenta solo si está al lado.
            var ocupado = visible(sepDe(otro)) ? col(otro).getBoundingClientRect().width : 0;
            var max = Math.min(LIM[cual][1], fx.getBoundingClientRect().width - ocupado - MIN_CENTRO);
            px = Math.round(Math.max(LIM[cual][0], Math.min(max, px)));
            anchos[cual] = px; poner(cual, px);
        }
        Object.keys(LIM).forEach(function (k) { poner(k, anchos[k]); });

        fx.querySelectorAll('[data-fx-sep]').forEach(function (s) {
            var cual = s.getAttribute('data-fx-sep'), signo = cual === 'riel' ? 1 : -1;
            s.addEventListener('pointerdown', function (e) {
                if (e.button !== 0) return;
                e.preventDefault();
                var x0 = e.clientX, w0 = col(cual).getBoundingClientRect().width;
                s.setPointerCapture(e.pointerId); s.classList.add('is-activo'); fx.classList.add('is-moviendo');
                var mover = function (ev) { fijar(cual, w0 + signo * (ev.clientX - x0)); };
                var soltar = function () {
                    s.removeEventListener('pointermove', mover); s.removeEventListener('pointerup', soltar); s.removeEventListener('pointercancel', soltar);
                    s.classList.remove('is-activo'); fx.classList.remove('is-moviendo'); guardar();
                };
                s.addEventListener('pointermove', mover); s.addEventListener('pointerup', soltar); s.addEventListener('pointercancel', soltar);
            });
            s.addEventListener('keydown', function (e) {
                var d = e.key === 'ArrowRight' ? 1 : e.key === 'ArrowLeft' ? -1 : 0;
                if (!d) return;
                e.preventDefault();
                fijar(cual, col(cual).getBoundingClientRect().width + d * signo * PASO); guardar();
            });
            s.addEventListener('dblclick', function () { delete anchos[cual]; poner(cual, null); guardar(); });
        });

        function alto() {
            var arriba = fx.getBoundingClientRect().top + window.scrollY;
            fx.style.setProperty('--fx-alto', Math.max(480, window.innerHeight - arriba - 12) + 'px');
        }
        alto();
        window.addEventListener('resize', function () { alto(); Object.keys(LIM).forEach(function (k) { if (anchos[k]) fijar(k, anchos[k]); }); });
    })();
})();
