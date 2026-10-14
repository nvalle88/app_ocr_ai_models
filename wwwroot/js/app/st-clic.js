/* ══════════════════════════════════════════════════════════════════════════
   Que se note el clic.

   Al pulsar una fila del historial, «Volver» o «Buscar» no pasaba nada visible
   hasta que llegaba la página siguiente, y eso se lee como que el clic no entró:
   se vuelve a pulsar, o se espera sin saber si está trabajando.

   Dos respuestas, para todo el Studio:
   1. Al apretar: el botón se hunde (CSS, st-clic.css). Es inmediato y no depende
      de nada.
   2. Si el clic VA A OTRA PÁGINA: una barra fina arriba, y el icono del botón o
      de la fila se cambia por un giro. Se quita sola al volver con «atrás» (la
      página sale de la caché del navegador tal como se dejó) y, por si la
      navegación no llega a ocurrir, a los 15 segundos.

   Solo se marca lo que de verdad navega. Se deja en paz: lo que abre otra
   pestaña, lo que descarga un fichero (la página no se va y el giro se quedaría
   pegado), los enlaces dentro de la misma página y lo que el propio código de la
   pantalla ya resolvió con preventDefault. Esto último se mira DESPUÉS de que
   corran todos los manejadores (setTimeout 0): un manejador delegado de jQuery
   en document se registra después que este y correría más tarde.

   Marcas para las vistas:
   - data-st-nav         el clic navega aunque su onclick haga preventDefault.
   - data-st-volver      el «Volver»: lleva a la pantalla de la que se llegó, con
                         sus filtros; si no hay de dónde, a su href (ver abajo).
   - data-st-sin-espera  no marcar nunca este elemento ni lo que lleva dentro.
   - data-st-fila        la fila entera se ve «abriendo» al pulsar un enlace suyo.
   - data-st-texto       en un botón de envío: el texto mientras espera
                         («Buscando…»).
   - data-st-giro        en un <i class="fa">: el icono que gira (si no, el primero).
   ══════════════════════════════════════════════════════════════════════════ */
(function () {
    'use strict';
    if (window.__stClic) return;
    window.__stClic = true;

    var ESPERA_MAX = 15000;
    var GIRO = 'fa fa-circle-o-notch fa-spin';
    var DESCARGA = /\/(Download|Descargar|Exportar|Adjunto)[^/]*$|\.(pdf|xlsx?|csv|zip|docx?)$/i;

    var marcados = [];
    var barra = null;
    var reloj = null;

    function barraNav() {
        if (barra) return barra;
        barra = document.createElement('div');
        barra.id = 'st-barra-nav';
        barra.setAttribute('aria-hidden', 'true');
        barra.innerHTML = '<i></i>';
        document.body.appendChild(barra);
        return barra;
    }

    // Gira el icono que la vista marca con data-st-giro; si no marca ninguno, el primero.
    function cambiarIcono(el) {
        var ico = el.querySelector('i.fa[data-st-giro]') || el.querySelector('i.fa');
        if (ico) {
            ico.setAttribute('data-st-ico', ico.className);
            ico.className = GIRO;
        }
    }

    function marcar(el, fila, texto) {
        if (!el || el.classList.contains('st-yendo')) return;
        el.setAttribute('data-st-html', el.innerHTML);
        el.classList.add('st-yendo');
        el.setAttribute('aria-busy', 'true');
        if (texto) {
            var giro = document.createElement('i');
            giro.className = GIRO;
            el.textContent = '';
            el.appendChild(giro);
            el.appendChild(document.createTextNode(' ' + texto));
        }
        else cambiarIcono(el);
        marcados.push(el);
        if (fila && fila !== el) {
            fila.classList.add('st-yendo');
            marcados.push(fila);
        }
        barraNav().classList.add('is-on');
        clearTimeout(reloj);
        reloj = setTimeout(limpiar, ESPERA_MAX);
    }

    function limpiar() {
        clearTimeout(reloj);
        marcados.forEach(function (el) {
            el.classList.remove('st-yendo');
            el.removeAttribute('aria-busy');
            var html = el.getAttribute('data-st-html');
            if (html != null) { el.innerHTML = html; el.removeAttribute('data-st-html'); }
        });
        marcados = [];
        document.querySelectorAll('form[data-st-enviando]').forEach(function (f) {
            f.removeAttribute('data-st-enviando');
        });
        if (barra) barra.classList.remove('is-on');
    }

    function vaAOtraPagina(a) {
        var crudo = a.getAttribute('href');
        if (!crudo || crudo.charAt(0) === '#' || /^(javascript|mailto|tel):/i.test(crudo)) return false;
        if (a.target && a.target !== '_self') return false;
        if (a.hasAttribute('download')) return false;
        var url;
        try { url = new URL(a.href, location.href); } catch (e) { return false; }
        if (url.origin !== location.origin) return false;
        if (url.pathname === location.pathname && url.search === location.search) return false;
        if (DESCARGA.test(url.pathname)) return false;
        return true;
    }

    // ── Enlaces: fila del historial, «Volver», tarjetas, pestañas de módulo… ──
    document.addEventListener('click', function (e) {
        if (e.button !== 0 || e.ctrlKey || e.metaKey || e.shiftKey || e.altKey) return;
        var a = e.target.closest && e.target.closest('a[href]');
        if (!a || a.closest('[data-st-sin-espera]')) return;
        var forzado = a.hasAttribute('data-st-nav');
        if (!forzado && !vaAOtraPagina(a)) return;
        setTimeout(function () {
            if (e.defaultPrevented && !forzado) return;
            marcar(a, a.closest('[data-st-fila]'));
        }, 0);
    });

    // ── Formularios: «Buscar», «Auditar»… ──
    document.addEventListener('submit', function (e) {
        var f = e.target;
        if (!f || f.closest('[data-st-sin-espera]')) return;
        if (f.target && f.target !== '_self') return;
        // Segundo envío del mismo formulario mientras espera: se ignora.
        if (f.hasAttribute('data-st-enviando')) { e.preventDefault(); return; }
        var boton = e.submitter ||
                    f.querySelector('button[type=submit], button:not([type]), input[type=submit]');
        setTimeout(function () {
            if (e.defaultPrevented) return;
            f.setAttribute('data-st-enviando', '1');
            // Si la pantalla ya atendió su botón (initLoadingForm de site.js lo deshabilita
            // y le pone su giro), no se toca: solo se enciende la barra.
            var yaAtendido = !boton || boton.tagName !== 'BUTTON' || boton.disabled ||
                             boton.querySelector('.fa-spin, .fa-spinner');
            if (!yaAtendido) marcar(boton, null, boton.getAttribute('data-st-texto'));
            else barraNav().classList.add('is-on');
            clearTimeout(reloj);
            reloj = setTimeout(limpiar, ESPERA_MAX);
        }, 0);
    });

    // Volver con «atrás»: la página sale de la caché tal como se dejó, con el giro.
    window.addEventListener('pageshow', function (e) { if (e.persisted) limpiar(); });

    // ── «Volver» (a[data-st-volver]) ──
    // No es el «atrás» del navegador: después de entrar, lo anterior es el login, y en el historial cada filtro es una
    // página más. Cada pantalla recuerda en la pestaña de qué pantalla se llegó (con su dirección completa: filtros y
    // página) y «Volver» lleva ahí. No cuentan el login ni la misma pantalla con otro filtro; al llegar con un «Volver»
    // no se recuerda nada nuevo (así historial → caso → volver → volver termina donde empezó, no en el caso). Sin de
    // dónde, el href del enlace.
    function prepararVolver() {
        var enlaces = document.querySelectorAll('a[data-st-volver]');
        var clave = 'st-volver:' + location.pathname, volviendo = 'st-volviendo';
        function leer(k) { try { return sessionStorage.getItem(k); } catch (e) { return null; } }
        function poner(k, v) { try { if (v == null) sessionStorage.removeItem(k); else sessionStorage.setItem(k, v); } catch (e) { /* sin almacenamiento: queda el href */ } }
        function sirve(url) {
            var u;
            try { u = new URL(url, location.href); } catch (e) { return null; }
            if (u.origin !== location.origin || /^\/Account\//i.test(u.pathname) || u.pathname === location.pathname) return null;
            return u.href;
        }
        var llegoVolviendo = leer(volviendo) === '1';
        poner(volviendo, null);
        if (!enlaces.length) return;
        var origen = !llegoVolviendo && document.referrer ? sirve(document.referrer) : null;
        if (origen) poner(clave, origen);
        var destino = origen || sirve(leer(clave) || '');
        enlaces.forEach(function (a) {
            if (destino) a.href = destino;
            a.addEventListener('click', function (e) {
                if (e.button === 0 && !e.ctrlKey && !e.metaKey && !e.shiftKey && !e.altKey) poner(volviendo, '1');
            });
        });
    }
    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', prepararVolver);
    else prepararVolver();
})();
