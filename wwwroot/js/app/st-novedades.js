/* ══════════════════════════════════════════════════════════════════════════
   Ayuda de Nexus: primeros pasos para quien llega y novedades para quien ya lo usa.

   - Quien entra por primera vez ve una bienvenida: «Empezar los primeros pasos» o
     «Ya conozco Nexus». Los primeros pasos son un capítulo por pantalla, que se
     ofrece cuando la persona llega a esa pantalla trabajando (el del caso, al
     abrir su primer caso). Al terminar uno, se dice qué sigue.
   - Quien ya lo usa ve las novedades: un aviso al entrar a una pantalla con algo
     nuevo, y el número en el botón «Ayuda».
   - El recorrido apaga la pantalla menos el elemento real del que se habla y lo
     explica en una burbuja. Los pasos de práctica esperan a que la persona lo
     haga (buscar, abrir una pestaña) y siguen solos.
   - El panel de «Ayuda» tiene los primeros pasos (con su avance) y las novedades,
     cada uno con «Muéstrame».

   El catálogo es wwwroot/novedades.json, separado por proceso (Auditoría de casos,
   Tipo de reembolso…): en una pantalla de un proceso, la ayuda es solo de ese
   proceso; en una pantalla común, cada proceso aparte. Un paso cuyo elemento no
   aparece se salta (otro rol, sin datos); algo solo cuenta como visto si se llegó
   a mostrar.
   Lo visto se guarda en este navegador, por usuario.
   ══════════════════════════════════════════════════════════════════════════ */
(function () {
    'use strict';
    var boton = document.getElementById('nxNovedades');
    if (!boton || !window.fetch || !window.Promise || window.__nxNovedades) return;
    window.__nxNovedades = true;

    var USUARIO = (boton.getAttribute('data-usuario') || 'anonimo').toLowerCase();
    var CLAVE_VISTAS = 'nx-novedades-vistas:' + USUARIO;
    var CLAVE_PENDIENTE = 'nx-novedad-pendiente';
    var CLAVE_POSPUESTO = 'nx-novedades-pospuesto:' + location.pathname.toLowerCase();
    var reducir = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    var punto = boton.querySelector('.nx-novedades-punto');
    // El proceso de esta pantalla (null en las comunes) y los que la persona tiene en el menú.
    var procesos = [], actual = null;
    var novedades = [], capitulos = [], bienvenida = null;
    var tour = null, panel = null, aviso = null, relojAviso = null, velo = null;

    // ── Utilidades ──
    function leer(alm, k) { try { return alm.getItem(k); } catch (e) { return null; } }
    function poner(alm, k, v) { try { if (v == null) alm.removeItem(k); else alm.setItem(k, v); } catch (e) { /* sin almacenamiento */ } }
    function vistas() { try { return JSON.parse(leer(localStorage, CLAVE_VISTAS) || '[]'); } catch (e) { return []; } }
    function esVista(n) { return vistas().indexOf(n.id) >= 0; }
    function marcarVista(n) {
        var v = vistas();
        if (v.indexOf(n.id) < 0) { v.push(n.id); poner(localStorage, CLAVE_VISTAS, JSON.stringify(v)); }
    }
    // Los primeros pasos van por proceso (activa | omitida | hecha). Auditoría conserva la clave de antes.
    function claveGuia() { return actual && actual.id !== 'auditoria' ? 'nx-guia:' + actual.id + ':' + USUARIO : 'nx-guia:' + USUARIO; }
    function guia() { return leer(localStorage, claveGuia()); }
    function ponerGuia(v) { poner(localStorage, claveGuia(), v); }
    // Nuevo en este proceso: no empezó ni omitió sus primeros pasos y no vio nada de su ayuda.
    function esNuevo() { return !guia() && !todos().some(esVista); }
    function esCapitulo(n) { return capitulos.indexOf(n) >= 0; }
    function todos() { return capitulos.concat(novedades); }
    function capitulosPendientes() { return capitulos.filter(function (c) { return !esVista(c); }); }
    function ruta(p) { return ((p || '').toLowerCase().replace(/\/+$/, '')) || '/'; }
    function deAqui(n) { return ruta(n.pantalla) === ruta(location.pathname); }
    function nodo(tag, clase, texto) { var e = document.createElement(tag); if (clase) e.className = clase; if (texto != null) e.textContent = texto; return e; }
    function fecha(iso) { var p = (iso || '').split('-'); return p.length === 3 ? p[2] + '/' + p[1] + '/' + p[0] : (iso || ''); }
    function boton_(texto, clase, hacer) { var b = nodo('button', 'nxn-btn' + (clase ? ' ' + clase : ''), texto); b.type = 'button'; b.addEventListener('click', hacer); return b; }
    // La caja de un elemento. Un contenedor «display: contents» (el resumen de liquidaciones junto a la ficha) no tiene
    // caja propia: se mide por lo que lleva dentro.
    function caja(e) {
        if (getComputedStyle(e).display !== 'contents') return e.getBoundingClientRect();
        var t = Infinity, l = Infinity, b = -Infinity, r = -Infinity;
        Array.prototype.forEach.call(e.children, function (h) {
            var x = caja(h);
            if (x.width > 0 && x.height > 0) { t = Math.min(t, x.top); l = Math.min(l, x.left); b = Math.max(b, x.bottom); r = Math.max(r, x.right); }
        });
        return t === Infinity ? { top: 0, left: 0, bottom: 0, right: 0, width: 0, height: 0 }
                              : { top: t, left: l, bottom: b, right: r, width: r - l, height: b - t };
    }
    function desplazable(e) { return getComputedStyle(e).display === 'contents' ? (e.firstElementChild || e) : e; }
    function visible(e) {
        if (!e) return false;
        var r = caja(e);
        return r.width > 0 && r.height > 0 && getComputedStyle(e).visibility !== 'hidden';
    }
    // Un selector que este navegador no entiende (p. ej. :has en uno viejo) no rompe el recorrido: ese paso se salta.
    function todosLos(sel) { try { return document.querySelectorAll(sel); } catch (e) { return []; } }
    function buscar(sel) {
        var l = todosLos(sel);
        for (var i = 0; i < l.length; i++) if (visible(l[i])) return l[i];
        return null;
    }
    // Lo que llega después (las liquidaciones, el panel que se abre) se espera un rato.
    function esperarElemento(sel, ms) {
        return new Promise(function (ok) {
            var e = buscar(sel);
            if (e) { ok(e); return; }
            var hasta = Date.now() + (ms || 1200);
            var t = setInterval(function () {
                var x = buscar(sel);
                if (x || Date.now() > hasta) { clearInterval(t); ok(x); }
            }, 150);
        });
    }

    // ── El botón: lo que falta ver (los capítulos pendientes de quien está empezando, y las novedades) ──
    function pintarBoton() {
        var n = novedades.filter(function (x) { return !esVista(x); }).length;
        if (esNuevo() && capitulos.length) n = capitulos.length;
        else if (guia() === 'activa') n += capitulosPendientes().length;
        boton.hidden = !novedades.length && !capitulos.length;
        punto.hidden = n === 0;
        punto.textContent = String(n);
        boton.setAttribute('aria-label', n ? 'Ayuda, ' + n + ' por ver' : 'Ayuda');
    }

    // ── Mensajes abajo a la derecha ──
    function cerrarAviso() { clearTimeout(relojAviso); if (aviso) { aviso.remove(); aviso = null; } }
    function mensaje(titulo, texto, acciones, segundos) {
        cerrarAviso();
        aviso = nodo('div', 'nxn-aviso');
        aviso.setAttribute('role', 'status');
        aviso.appendChild(nodo('h2', null, titulo));
        if (texto) aviso.appendChild(nodo('p', null, texto));
        if (acciones && acciones.length) {
            var acc = nodo('div', 'nxn-aviso-acc');
            acciones.forEach(function (a) { acc.appendChild(boton_(a.texto, a.clase, a.hacer)); });
            aviso.appendChild(acc);
        }
        document.body.appendChild(aviso);
        if (segundos) relojAviso = setTimeout(cerrarAviso, segundos * 1000);
    }
    function ahoraNo() { poner(sessionStorage, CLAVE_POSPUESTO, '1'); cerrarAviso(); }
    function ofrecerNovedades(nuevas) {
        mensaje(nuevas.length === 1 ? 'Hay algo nuevo en esta pantalla' : 'Hay ' + nuevas.length + ' novedades en esta pantalla',
            nuevas.map(function (n) { return n.titulo; }).join('. ') + '.',
            [{ texto: 'Ver recorrido', hacer: function () { iniciarRecorrido(nuevas); } },
             { texto: 'Ahora no', clase: 'is-texto', hacer: ahoraNo }]);
    }
    function ofrecerCapitulo(c) {
        var hechos = capitulos.length - capitulosPendientes().length;
        mensaje('Primeros pasos: ' + c.titulo, 'Parte ' + (capitulos.indexOf(c) + 1) + ' de ' + capitulos.length +
                (hechos ? ' (' + hechos + ' hecha' + (hechos === 1 ? '' : 's') + ').' : '.') + ' Te mostramos esta pantalla en un minuto.',
            [{ texto: 'Ver cómo funciona', hacer: function () { iniciarRecorrido([c]); } },
             { texto: 'Ahora no', clase: 'is-texto', hacer: ahoraNo }]);
    }

    // ── La bienvenida (solo la primera vez) ──
    function mostrarBienvenida() {
        cerrarAviso();
        velo = nodo('div', 'nxn-velo');
        var d = nodo('div', 'nxn-bienvenida');
        d.setAttribute('role', 'dialog');
        d.setAttribute('aria-modal', 'true');
        d.setAttribute('aria-labelledby', 'nxnBienvTitulo');
        var h = nodo('h2', null, bienvenida.titulo); h.id = 'nxnBienvTitulo';
        d.appendChild(h);
        d.appendChild(nodo('p', 'nxn-bienv-texto', bienvenida.texto));
        var ol = nodo('ol', 'nxn-capitulos');
        capitulos.forEach(function (c) {
            var li = nodo('li');
            li.appendChild(nodo('b', null, c.titulo));
            li.appendChild(nodo('span', null, c.donde || ''));
            ol.appendChild(li);
        });
        d.appendChild(ol);
        var acc = nodo('div', 'nxn-bienv-acc');
        var empezar = boton_('Empezar los primeros pasos', null, function () { cerrarBienvenida(); empezarGuia(); });
        acc.appendChild(empezar);
        acc.appendChild(boton_('Ya conozco Nexus', 'is-texto', function () {
            ponerGuia('omitida');
            cerrarBienvenida(); pintarBoton(); ofrecerAqui();
        }));
        d.appendChild(acc);
        if (bienvenida.nota) d.appendChild(nodo('p', 'nxn-bienv-nota', bienvenida.nota));
        velo.appendChild(d);
        document.body.appendChild(velo);
        empezar.focus();
        velo.addEventListener('keydown', function (e) {
            if (e.key === 'Escape') { cerrarBienvenida(); return; }   // se vuelve a ofrecer la próxima vez
            if (e.key !== 'Tab') return;
            // El foco no se escapa del diálogo.
            var f = d.querySelectorAll('button'), a = f[0], z = f[f.length - 1];
            if (e.shiftKey && document.activeElement === a) { e.preventDefault(); z.focus(); }
            else if (!e.shiftKey && document.activeElement === z) { e.preventDefault(); a.focus(); }
        });
    }
    function cerrarBienvenida() { if (velo) { velo.remove(); velo = null; } }
    function empezarGuia() {
        ponerGuia('activa');
        // Lo que hoy es novedad, para quien empieza ya es parte de lo que aprende.
        novedades.forEach(marcarVista);
        pintarBoton();
        var c = capitulosPendientes().filter(deAqui)[0];
        if (c) { iniciarRecorrido([c]); return; }
        var sig = capitulosPendientes()[0];
        if (sig && sig.ir) mensaje('Empecemos por: ' + sig.titulo, sig.donde ? sig.donde + '.' : null,
            [{ texto: 'Ir', hacer: function () { poner(sessionStorage, CLAVE_PENDIENTE, sig.id); location.assign(sig.ir); } }]);
    }

    // ── El recorrido ──
    // Lo que una novedad necesita en pantalla para tener sentido (la de liquidaciones: un paciente con atenciones). Si no
    // está, se dice y queda pendiente para la próxima vez, en lugar de apagar la pantalla para nada.
    function iniciarRecorrido(items) {
        cerrarAviso(); cerrarPanel(); cerrarBienvenida(); terminarRecorrido(false);
        var solo = items.length === 1 ? items[0] : null;
        if (solo && solo.requiere) {
            esperarElemento(solo.requiere, solo.requiereEsperar || 9000).then(function (e) {
                if (e) arrancarRecorrido(items);
                else noHayQueMostrar(solo, solo.requiereTexto);
            });
            return;
        }
        arrancarRecorrido(items);
    }
    function noHayQueMostrar(n, texto) {
        poner(sessionStorage, CLAVE_PENDIENTE, n.id);
        mensaje('Aquí no hay qué mostrar', (texto || 'Esta pantalla no tiene lo que muestra el recorrido.') + ' ' + (n.irTexto || ''), null, 8);
    }
    function arrancarRecorrido(items) {
        var pasos = [];
        items.forEach(function (n) {
            n.pasos.forEach(function (p) {
                // Lo que la pantalla no tiene y no va a llegar (otro rol, una sola página): fuera desde ya, para contar bien.
                if (!p.esperar && !p.practica && !todosLos(p.el).length) return;
                pasos.push({ paso: p, item: n });
            });
        });
        if (!pasos.length) return;
        tour = { pasos: pasos, items: items, i: -1, el: null, mostrados: 0, faltaron: 0, oyente: null, tipo: null, token: null,
                 foco: nodo('div', 'nxn-foco'), burbuja: crearBurbuja() };
        tour.foco.setAttribute('aria-hidden', 'true');
        // El foco y la burbuja entran a la página con el primer paso que aparece: mientras tanto, la pantalla no se apaga.
        window.addEventListener('scroll', reubicarPronto, true);
        window.addEventListener('resize', reubicarPronto);
        document.addEventListener('keydown', teclas, true);
        // Lo que la pantalla cambia sola también mueve el foco: los prestadores llegan en segundo plano y su chip
        // reemplaza al «Verificando…»; un panel que se abre empuja lo de abajo. Lo que cambia la burbuja no cuenta.
        if (window.MutationObserver) {
            tour.vigia = new MutationObserver(function (cambios) {
                for (var k = 0; k < cambios.length; k++) {
                    var t = cambios[k].target;
                    if (tour && !tour.burbuja.contains(t) && t !== tour.foco) { reubicarPronto(); return; }
                }
            });
            tour.vigia.observe(document.body, { childList: true, subtree: true, attributes: true, attributeFilter: ['hidden', 'class', 'open', 'aria-expanded'] });
        }
        ir(0, 1);
    }

    function ir(i, dir) {
        if (!tour) return;
        if (i < 0) { ir(0, 1); return; }
        if (i >= tour.pasos.length) { terminarRecorrido(true, true); return; }
        var token = tour.token = {};
        var p = tour.pasos[i].paso;
        tour.burbuja.setAttribute('aria-busy', 'true');
        if (tour.mostrados > 0) tour.burbuja.querySelector('.nxn-paso').textContent = 'Buscando el siguiente paso…';
        // La espera larga es solo mientras la pantalla termina de cargar (el primer paso); después, lo que no aparece
        // enseguida no va a aparecer (un paciente sin atenciones no tiene pestaña de liquidaciones).
        var ms = dir < 0 ? 300 : tour.mostrados === 0 ? p.esperar : Math.min(p.esperar || 1500, 1500);
        esperarElemento(p.el, ms).then(function (e) {
            if (!tour || tour.token !== token) return;
            tour.burbuja.setAttribute('aria-busy', 'false');
            if (!e) {
                // No está: se salta. Si dependía de datos de la pantalla (esperar), faltó una parte del recorrido.
                if (dir > 0 && p.esperar) tour.faltaron++;
                ir(i + dir, dir);
                return;
            }
            mostrar(i, e);
        });
    }

    function mostrar(i, e) {
        quitarPractica();
        tour.i = i; tour.el = e; tour.mostrados++;
        if (!tour.foco.parentNode) { document.body.appendChild(tour.foco); document.body.appendChild(tour.burbuja); }
        var item = tour.pasos[i], p = item.paso;
        // Un elemento más alto que media pantalla (el ticket de Zendesk) se muestra desde su inicio: centrado, su borde
        // quedaría fuera de la vista y no se sabría qué se señala.
        var alto = caja(e).height > window.innerHeight * 0.55, mover = desplazable(e);
        if (alto && !mover.style.scrollMarginTop) mover.style.scrollMarginTop = '24px';
        mover.scrollIntoView({ block: alto ? 'start' : 'center', inline: 'nearest', behavior: reducir ? 'auto' : 'smooth' });
        llenar(item, i);
        reubicar();
        setTimeout(reubicar, reducir ? 0 : 380);
        if (p.practica) escucharPractica(p);
        // En la práctica, el cursor ya queda donde hay que escribir.
        var f = p.practica && p.practica.foco ? document.querySelector(p.practica.foco) : null;
        try { (f || tour.burbuja.querySelector('[data-nxn="siguiente"]')).focus({ preventScroll: true }); } catch (x) { /* viejo */ }
    }

    function crearBurbuja() {
        var b = nodo('div', 'nxn-burbuja');
        b.setAttribute('role', 'dialog');
        b.setAttribute('aria-modal', 'false');
        b.setAttribute('aria-labelledby', 'nxnTitulo');
        b.setAttribute('aria-describedby', 'nxnTexto');
        b.innerHTML = '<div class="nxn-pico"></div><div class="nxn-paso"></div><h2 id="nxnTitulo"></h2><p id="nxnTexto"></p>' +
            '<div class="nxn-practica" hidden><i class="fa fa-hand-pointer-o" aria-hidden="true"></i><span></span></div>' +
            '<div class="nxn-pie"><button type="button" class="nxn-btn is-texto" data-nxn="saltar">Saltar recorrido</button>' +
            '<span class="nxn-espacio"></span><button type="button" class="nxn-btn is-suave" data-nxn="anterior">Anterior</button>' +
            '<button type="button" class="nxn-btn" data-nxn="siguiente">Siguiente</button></div>';
        b.addEventListener('click', function (ev) {
            var a = ev.target.closest && ev.target.closest('[data-nxn]');
            if (!a || !tour) return;
            var que = a.getAttribute('data-nxn');
            if (que === 'saltar') terminarRecorrido(true, false);
            else if (que === 'anterior') ir(tour.i - 1, -1);
            else ir(tour.i + 1, 1);
        });
        return b;
    }

    function llenar(item, i) {
        var b = tour.burbuja, p = item.paso, n = tour.pasos.length, ultimo = i === n - 1;
        b.querySelector('.nxn-paso').textContent = (esCapitulo(item.item) ? 'Primeros pasos. ' : '') + 'Paso ' + (i + 1) + ' de ' + n;
        b.querySelector('h2').textContent = p.titulo;
        b.querySelector('p').textContent = p.texto;
        var pr = b.querySelector('.nxn-practica');
        pr.hidden = !p.practica;
        pr.classList.remove('is-hecha');
        if (p.practica) {
            pr.querySelector('.fa').className = 'fa fa-hand-pointer-o';
            pr.querySelector('span').textContent = p.practica.pide;
        }
        b.querySelector('[data-nxn="anterior"]').hidden = i === 0;
        var sig = b.querySelector('[data-nxn="siguiente"]');
        sig.textContent = ultimo ? 'Terminar' : 'Siguiente';
        // En la práctica, lo principal es hacerlo: «Siguiente» queda en segundo plano.
        sig.classList.toggle('is-suave', !!p.practica && !ultimo);
    }

    function escucharPractica(p) {
        var pr = p.practica, sel = pr.en || p.el, yo = tour.i, ultimo = yo === tour.pasos.length - 1;
        tour.tipo = pr.tipo || 'click';
        tour.oyente = function (ev) {
            if (!tour || !ev.target.closest || !ev.target.closest(sel)) return;
            quitarPractica();
            // Si es lo último y lleva a otra pantalla (buscar el primer sobre), se cierra ya: la navegación no espera.
            if (ultimo) { terminarRecorrido(true, true); return; }
            var caja = tour.burbuja.querySelector('.nxn-practica');
            caja.classList.add('is-hecha');
            caja.querySelector('.fa').className = 'fa fa-check-circle';
            caja.querySelector('span').textContent = 'Hecho.';
            // Se deja ver el resultado (la búsqueda, el panel que se abre) antes de seguir.
            setTimeout(function () { if (tour && tour.i === yo) ir(yo + 1, 1); }, 1100);
        };
        document.addEventListener(tour.tipo, tour.oyente, true);
    }
    function quitarPractica() {
        if (tour && tour.oyente) { document.removeEventListener(tour.tipo, tour.oyente, true); tour.oyente = null; }
    }

    var pendienteRaf = false;
    function reubicarPronto() {
        if (pendienteRaf) return;
        pendienteRaf = true;
        requestAnimationFrame(function () { pendienteRaf = false; reubicar(); });
    }
    function reubicar() {
        if (!tour || !tour.el) return;
        var e = tour.el;
        // La sección se recargó (buscar, filtrar): el elemento es otro, con el mismo selector.
        if (!document.contains(e) || !visible(e)) {
            var otro = buscar(tour.pasos[tour.i].paso.el);
            if (!otro) return;
            e = tour.el = otro;
        }
        var r = caja(e), m = 6, gap = 14;
        var fs = tour.foco.style;
        fs.top = (r.top - m) + 'px'; fs.left = (r.left - m) + 'px';
        fs.width = (r.width + 2 * m) + 'px'; fs.height = (r.height + 2 * m) + 'px';
        var b = tour.burbuja, bw = b.offsetWidth, bh = b.offsetHeight;
        var vw = document.documentElement.clientWidth, vh = window.innerHeight;
        var abajo = r.bottom + m + gap + bh <= vh - 8 || r.top - m - gap - bh < 8;
        var top = abajo ? r.bottom + m + gap : r.top - m - gap - bh;
        top = Math.max(8, Math.min(top, vh - bh - 8));
        var left = Math.max(16, Math.min(r.left, vw - bw - 16));
        b.style.top = top + 'px';
        b.style.left = left + 'px';
        var pico = b.querySelector('.nxn-pico');
        pico.className = 'nxn-pico ' + (abajo ? 'is-arriba' : 'is-abajo');
        pico.style.left = Math.max(14, Math.min(r.left + Math.min(r.width, 160) / 2 - left - 7, bw - 28)) + 'px';
    }

    function teclas(e) {
        if (!tour) return;
        if (e.key === 'Escape') { e.preventDefault(); terminarRecorrido(true, false); return; }
        if (!tour.burbuja.contains(document.activeElement)) return;
        if (e.key === 'ArrowRight') { e.preventDefault(); ir(tour.i + 1, 1); }
        else if (e.key === 'ArrowLeft' && tour.i > 0) { e.preventDefault(); ir(tour.i - 1, -1); }
    }

    function terminarRecorrido(marcar, completo) {
        if (!tour) return;
        quitarPractica();
        window.removeEventListener('scroll', reubicarPronto, true);
        window.removeEventListener('resize', reubicarPronto);
        document.removeEventListener('keydown', teclas, true);
        if (tour.vigia) tour.vigia.disconnect();
        tour.foco.remove();
        tour.burbuja.remove();
        var t = tour;
        tour = null;
        var solo = t.items.length === 1 ? t.items[0] : null;
        if (!marcar) return;
        // No apareció nada de lo que se iba a mostrar: se dice, y queda para la próxima vez.
        if (t.mostrados === 0) { if (completo && solo) noHayQueMostrar(solo, solo.requiereTexto); return; }
        // Faltó una parte porque esta pantalla no tenía esos datos: no cuenta como visto y se ofrece en la próxima.
        if (completo && t.faltaron > 0 && solo) {
            poner(sessionStorage, CLAVE_PENDIENTE, solo.id);
            mensaje('Faltó una parte', 'Esta pantalla no tiene todo lo que muestra el recorrido. ' + (solo.irTexto || 'Lo seguimos la próxima vez.'), null, 7);
            return;
        }
        t.items.forEach(marcarVista);
        pintarBoton();
        if (solo && esCapitulo(solo)) { cerrarCapitulo(); return; }
        mensaje(completo ? 'Listo' : 'Recorrido cerrado', 'Lo vuelves a ver cuando quieras en Ayuda, arriba a la derecha.', null, 5);
    }
    // Un capítulo menos: qué sigue, o la despedida.
    function cerrarCapitulo() {
        var faltan = capitulosPendientes();
        if (!faltan.length) {
            ponerGuia('hecha');
            pintarBoton();
            mensaje('Terminaste los primeros pasos', 'Lo que se agregue a Nexus te lo mostramos en Ayuda, arriba a la derecha.', null, 8);
            return;
        }
        var sig = faltan[0], acciones = null;
        if (sig.ir && !deAqui(sig))
            acciones = [{ texto: 'Ir', hacer: function () { poner(sessionStorage, CLAVE_PENDIENTE, sig.id); location.assign(sig.ir); } },
                        { texto: 'Después', clase: 'is-texto', hacer: cerrarAviso }];
        mensaje('Listo. Lo que sigue: ' + sig.titulo, sig.ir ? (sig.donde ? sig.donde + '.' : null) : (sig.irTexto || null), acciones, acciones ? 0 : 7);
    }

    // ── El panel de Ayuda ──
    function crearPanel() {
        var p = nodo('div', 'nxn-panel');
        p.id = 'nxNovedadesPanel';
        p.setAttribute('role', 'dialog');
        p.setAttribute('aria-labelledby', 'nxnPanelTitulo');
        p.hidden = true;
        p.innerHTML = '<div class="nxn-panel-cab"><h2 id="nxnPanelTitulo">Ayuda</h2>' +
            '<button type="button" class="nxn-cerrar" aria-label="Cerrar">&times;</button></div><div class="nxn-panel-cuerpo"></div>';
        p.querySelector('.nxn-cerrar').addEventListener('click', function () { cerrarPanel(); boton.focus(); });
        return p;
    }
    function itemPanel(n, capitulo) {
        var li = nodo('li', 'nxn-item');
        var vista = esVista(n);
        var cab = nodo('div', 'nxn-item-fecha', capitulo ? (n.donde || '') : fecha(n.fecha));
        if (capitulo && vista) { var ok = nodo('span', 'nxn-hecho', 'Hecho'); cab.appendChild(ok); }
        if (!capitulo && !vista) cab.appendChild(nodo('span', 'nxn-nueva', 'Nueva'));
        li.appendChild(cab);
        li.appendChild(nodo('h3', null, n.titulo));
        if (n.resumen) li.appendChild(nodo('p', null, n.resumen));
        li.appendChild(boton_(capitulo && vista ? 'Repasar' : 'Muéstrame', 'is-suave', function () { mostrarItem(n); }));
        if (!deAqui(n) && !n.ir && n.irTexto) li.appendChild(nodo('span', 'nxn-item-nota', n.irTexto));
        return li;
    }
    function seccionPrimerosPasos() {
        var s = nodo('section', 'nxn-seccion');
        var hechos = capitulos.length - capitulosPendientes().length;
        var cab = nodo('div', 'nxn-seccion-cab');
        cab.appendChild(nodo('h3', null, 'Primeros pasos'));
        cab.appendChild(nodo('span', null, hechos + ' de ' + capitulos.length));
        s.appendChild(cab);
        var barra = nodo('div', 'nxn-avance');
        barra.setAttribute('role', 'progressbar');
        barra.setAttribute('aria-valuemin', '0');
        barra.setAttribute('aria-valuemax', String(capitulos.length));
        barra.setAttribute('aria-valuenow', String(hechos));
        barra.setAttribute('aria-label', 'Primeros pasos hechos');
        var lleno = nodo('div'); lleno.style.width = Math.round(100 * hechos / capitulos.length) + '%';
        barra.appendChild(lleno);
        s.appendChild(barra);
        var ul = nodo('ul', 'nxn-lista');
        capitulos.forEach(function (c) { ul.appendChild(itemPanel(c, true)); });
        s.appendChild(ul);
        return s;
    }
    function seccionNovedades(lista, titulo) {
        var s = nodo('section', 'nxn-seccion');
        var cab = nodo('div', 'nxn-seccion-cab');
        cab.appendChild(nodo('h3', null, titulo || 'Novedades'));
        if (titulo) cab.appendChild(nodo('span', null, 'Novedades'));
        s.appendChild(cab);
        var ul = nodo('ul', 'nxn-lista');
        lista.slice().sort(function (a, b) { return (b.fecha || '').localeCompare(a.fecha || ''); })
            .forEach(function (n) { ul.appendChild(itemPanel(n, false)); });
        s.appendChild(ul);
        return s;
    }
    function llenarPanel() {
        var c = panel.querySelector('.nxn-panel-cuerpo');
        c.textContent = '';
        panel.querySelector('#nxnPanelTitulo').textContent = actual ? 'Ayuda de ' + actual.nombre : 'Ayuda';
        if (!actual) {
            // Pantalla común (Anexos, Seguridad…): cada proceso por separado, con lo suyo.
            procesos.forEach(function (p) { if ((p.novedades || []).length) c.appendChild(seccionNovedades(p.novedades, p.nombre)); });
            return;
        }
        // Quien está empezando ve primero sus primeros pasos; quien ya conoce el proceso, primero las novedades.
        var empezando = esNuevo() || guia() === 'activa';
        if (empezando && capitulos.length) c.appendChild(seccionPrimerosPasos());
        if (novedades.length) c.appendChild(seccionNovedades(novedades));
        if (!empezando && capitulos.length) c.appendChild(seccionPrimerosPasos());
    }
    function abrirPanel() {
        cerrarAviso();
        if (!panel) { panel = crearPanel(); document.body.appendChild(panel); }
        llenarPanel();
        panel.hidden = false;
        boton.setAttribute('aria-expanded', 'true');
        panel.querySelector('.nxn-cerrar').focus();
        document.addEventListener('mousedown', fueraDelPanel, true);
    }
    function cerrarPanel() {
        if (!panel || panel.hidden) return;
        panel.hidden = true;
        boton.setAttribute('aria-expanded', 'false');
        document.removeEventListener('mousedown', fueraDelPanel, true);
    }
    function fueraDelPanel(e) { if (panel && !panel.contains(e.target) && !boton.contains(e.target)) cerrarPanel(); }

    // «Muéstrame»: aquí mismo, o llevando a su pantalla; si esa pantalla necesita un caso o un sobre, queda pendiente.
    function mostrarItem(n) {
        // Quien abre los primeros pasos desde Ayuda ya no es «nuevo»: no se le muestra la bienvenida encima.
        if (esCapitulo(n) && !guia()) ponerGuia('activa');
        if (deAqui(n)) { iniciarRecorrido([n]); return; }
        poner(sessionStorage, CLAVE_PENDIENTE, n.id);
        if (n.ir) { location.assign(n.ir); return; }
        cerrarPanel();
        mensaje('Queda pendiente', n.irTexto || 'Se muestra cuando entres a esa pantalla.', null, 6);
    }

    // ── Arranque ──
    // Lo que se ofrece al entrar: lo pedido con «Muéstrame»; si no, la bienvenida (primera vez), el capítulo de esta
    // pantalla (quien está empezando) o las novedades de esta pantalla. Una cosa a la vez.
    function ofrecerAqui() {
        if (leer(sessionStorage, CLAVE_POSPUESTO)) return;
        if (guia() === 'activa') {
            var c = capitulosPendientes().filter(deAqui)[0];
            if (c) {
                esperarElemento(c.pasos[0].el, c.pasos[0].esperar || 1500).then(function (e) { if (e && !tour) ofrecerCapitulo(c); });
                return;
            }
        }
        var nuevas = novedades.filter(function (x) { return deAqui(x) && !esVista(x); });
        if (!nuevas.length) return;
        // Se ofrece solo si la pantalla tiene qué mostrar (el primer paso aparece).
        Promise.all(nuevas.map(function (x) { return esperarElemento(x.requiere || x.pasos[0].el, x.requiere ? (x.requiereEsperar || 9000) : (x.pasos[0].esperar || 1500)); }))
            .then(function (els) {
                var con = nuevas.filter(function (x, i) { return !!els[i]; });
                if (con.length && !tour) ofrecerNovedades(con);
            });
    }
    function arrancar() {
        pintarBoton();
        var pendiente = leer(sessionStorage, CLAVE_PENDIENTE);
        var n = pendiente ? todos().filter(function (x) { return x.id === pendiente && deAqui(x); })[0] : null;
        if (n) { poner(sessionStorage, CLAVE_PENDIENTE, null); setTimeout(function () { iniciarRecorrido([n]); }, 500); return; }
        if (esNuevo() && bienvenida && capitulos.length) { setTimeout(mostrarBienvenida, 600); return; }
        ofrecerAqui();
    }

    boton.addEventListener('click', function () { if (panel && !panel.hidden) cerrarPanel(); else abrirPanel(); });
    document.addEventListener('keydown', function (e) { if (e.key === 'Escape' && panel && !panel.hidden && !tour) { cerrarPanel(); boton.focus(); } });
    fetch(boton.getAttribute('data-catalogo'), { credentials: 'same-origin', cache: 'no-cache' })
        .then(function (r) { return r.ok ? r.json() : {}; })
        .then(function (c) {
            // Un proceso sale solo a quien lo tiene en el menú de arriba, que ya respeta los roles: a un clasificador no
            // se le habla de Auditoría ni a un auditor de Tipo de reembolso.
            procesos = ((c && c.procesos) || []).filter(function (p) {
                return !p.menu || !!document.querySelector('.nx-nav a[href="' + p.menu + '"]');
            });
            var aqui = ruta(location.pathname);
            actual = procesos.filter(function (p) {
                return (p.rutas || []).some(function (r) { var x = ruta(r); return aqui === x || (x !== '/' && aqui.indexOf(x + '/') === 0); });
            })[0] || null;
            // En la pantalla de un proceso, solo lo suyo; en una común, las novedades de cada proceso (sin bienvenida).
            novedades = [].concat.apply([], (actual ? [actual] : procesos).map(function (p) { return p.novedades || []; }));
            var pp = actual && actual.primerosPasos;
            capitulos = (pp && pp.capitulos) || [];
            bienvenida = pp && pp.bienvenida;
            arrancar();
        })
        .catch(function () { /* sin catálogo, sin ayuda: la pantalla sigue igual */ });
})();
