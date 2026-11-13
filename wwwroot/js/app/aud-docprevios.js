// Los sobres anteriores del paciente (12 meses, con sus soportes y facturas, agrupados por diagnóstico, y «Buscar en
// reembolsos anteriores» el que falta, también desde el «Falta: …» del dictamen). Al abrir el caso se pide EN SEGUNDO PLANO
// solo lo liviano ([data-docprevios-url]): el chip que cuenta y el cajón vacío, como Contratos, Liquidaciones y el formulario
// de visaciones (el chip en la ficha [data-docprev-slot=chip], el cajón al <body> y su pestaña «Previos» a la izquierda; el
// mismo .hp de aud-historial.js). Lo de adentro (los nombres en M-Files, los tickets, Zendesk, las miniaturas) se pide al
// ABRIR el cajón [data-dp-cuerpo]: si nadie lo abre, no se toca M-Files ni Zendesk. El ↻ (chip y cajón) vuelve a leer sin lo
// guardado; si algo falla, «Reintentar». Si no hay sobres, el chip y el cajón lo dicen (la pestaña sigue en su lugar).
(function () {
    var ID = 'audDocPrev';
    var url = null;

    function estado(lugar, clave) {
        var viejo = lugar.querySelector('.aud-visa-estado-carga');
        if (viejo) viejo.remove();
        var m = {
            cargando: { tono: 'muted', icono: 'fa-spinner fa-spin', texto: 'Buscando documentos de sobres anteriores…' },
            fallo:    { tono: 'warn', icono: 'fa-exclamation-triangle', texto: 'No se pudieron leer los sobres anteriores', reintentar: true },
            sinPaciente: { tono: 'muted', icono: 'fa-folder-open-o', texto: 'Sobres anteriores: el paciente no está identificado en Armonix' },
            sesion:   { tono: 'warn', icono: 'fa-exclamation-triangle', texto: 'Tu sesión venció: recarga la página' }
        }[clave];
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

    function conReconsultar(lugar) {
        var grupo = document.createElement('div');
        grupo.className = 'aud-hist-grupo';
        while (lugar.firstChild) grupo.appendChild(lugar.firstChild);
        var b = document.createElement('button');
        b.type = 'button'; b.className = 'aud-hist-reconsultar-btn';
        b.title = 'Volver a consultar los sobres anteriores'; b.setAttribute('aria-label', 'Volver a consultar los sobres anteriores');
        var i = document.createElement('i'); i.className = 'fa fa-refresh'; i.setAttribute('aria-hidden', 'true');
        b.appendChild(i);
        b.addEventListener('click', function () { cargar(true, b); });
        grupo.appendChild(b);
        lugar.appendChild(grupo);
    }

    // La pestaña lateral «Previos»: el número es cuántos sobres hay; ámbar si alguno es del mismo diagnóstico.
    function pestanaLateral(hp) {
        var tabs = document.querySelector('.aud-tabs');
        var vieja = tabs && tabs.querySelector('.aud-reopen-docprev');
        if (vieja) vieja.remove();
        if (!tabs || !hp) return;
        var b = document.createElement('button');
        b.type = 'button'; b.className = 'aud-reopen aud-reopen-docprev is-visible';   // su propia clase: aud-visacion.js reemplaza «.aud-reopen-visa»
        b.setAttribute('data-hist-abrir', ID); b.setAttribute('aria-controls', ID);
        b.setAttribute('aria-expanded', hp.classList.contains('is-abierto') ? 'true' : 'false');
        b.title = hp.getAttribute('data-docprev-chip') || 'Documentos de sobres anteriores';
        var i = document.createElement('i'); i.className = 'fa fa-folder-open-o'; i.setAttribute('aria-hidden', 'true');
        b.appendChild(i); b.appendChild(document.createTextNode(' Previos'));
        var total = parseInt(hp.getAttribute('data-docprev-total') || '0', 10);
        if (total > 0) {
            var badge = document.createElement('span');
            badge.className = 'hp-tab-badge aud-visa-badge';
            if (hp.getAttribute('data-docprev-mismo') === '0') badge.style.background = 'var(--rc-circulo)';
            badge.textContent = String(total);
            badge.setAttribute('aria-label', total + (total === 1 ? ' sobre' : ' sobres') + ' del paciente, antes y después de este');
            b.appendChild(badge);
        }
        tabs.appendChild(b);
    }

    // La miniatura de cada documento: de un PDF, su primera hoja (StPdfViewer la deja en su caché y abrirlo después es
    // inmediato); de una foto, la foto. Cada una se pide cuando se ve en el cajón (no todas de golpe a M-Files). Si no se puede
    // pintar (una foto HEIC, M-Files no respondió), queda el ícono.
    function pintar(el) {
        if (el.getAttribute('data-hecha')) return;
        el.setAttribute('data-hecha', '1');
        var listo = function (src) { el.style.backgroundImage = 'url("' + src + '")'; el.classList.add('is-lista'); };
        var foto = el.getAttribute('data-dp-foto');
        if (foto) {
            var img = new Image();
            img.onload = function () { listo(foto); };
            img.src = foto;
            return;
        }
        if (window.StPdfViewer && StPdfViewer.portada)
            StPdfViewer.portada(el.getAttribute('data-dp-portada'), 96).then(function (src) { if (src) listo(src); });
    }
    function portadas(hp) {
        if (!hp || hp.hidden) return;
        var pendientes = hp.querySelectorAll('[data-dp-portada]:not([data-hecha]), [data-dp-foto]:not([data-hecha])');
        if (!window.IntersectionObserver) { pendientes.forEach(pintar); return; }
        if (!hp._dpVer) hp._dpVer = new IntersectionObserver(function (vistas) {
            vistas.forEach(function (v) { if (v.isIntersecting) { hp._dpVer.unobserve(v.target); pintar(v.target); } });
        }, { rootMargin: '200px 0px' });
        pendientes.forEach(function (el) { hp._dpVer.observe(el); });
    }
    function vigilar(hp) {
        if (!window.MutationObserver || hp.dataset.vigilado) return;
        hp.dataset.vigilado = '1';
        // Al abrirse el cajón: lo de adentro la primera vez; después, las miniaturas que se ven y lo de Zendesk de cada sobre.
        new MutationObserver(function () {
            if (hp.hidden) return;
            if (hp.dataset.cuerpo === 'listo') { portadas(hp); gestiones(hp); } else cuerpo(hp);
        }).observe(hp, { attributes: true, attributeFilter: ['hidden'] });
    }

    // ── Lo de adentro del cajón: se pide al abrirlo (una vez). Mientras llega dice «Trayendo…»; si falla, «Reintentar». Devuelve
    //    una promesa (true si llegó) que comparten quienes la piden a la vez: abrir el cajón y buscar desde el dictamen ──
    function cuerpo(hp) {
        if (hp._cuerpo) return hp._cuerpo;
        var caja = hp.querySelector('[data-dp-cuerpo]');
        if (!caja) { hp.dataset.cuerpo = 'listo'; return Promise.resolve(true); }   // sin sobres: el cajón ya trae su aviso
        // Si el adelanto falló, al abrir se vuelve a pedir: mientras llega, se dice (no queda el aviso del fallo anterior).
        if (hp.dataset.cuerpo === 'fallo') zdLinea(caja, 'dp-zd-cargando dp-cuerpo-estado', 'fa-spinner fa-spin', 'Trayendo los sobres anteriores…');
        hp.dataset.cuerpo = 'cargando';
        caja.setAttribute('aria-busy', 'true');
        zdLinea(caja, 'dp-zd-cargando dp-cuerpo-estado', 'fa-spinner fa-spin', 'Trayendo los sobres y sus documentos…');
        var ctl = window.AbortController ? new AbortController() : null;
        var reloj = ctl ? setTimeout(function () { ctl.abort(); }, 45000) : null;
        hp._cuerpo = fetch(caja.getAttribute('data-dp-cuerpo'), { credentials: 'same-origin', signal: ctl ? ctl.signal : undefined, headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (r) {
                if (r.redirected) throw 'sesion';
                if (r.status !== 200) throw 'fallo';
                return r.text();
            }).then(function (html) {
                caja.innerHTML = html;
                hp.dataset.cuerpo = 'listo';
                portadas(hp);
                gestiones(hp);
                nombres(hp);
                refrescar(hp);
                preparar(hp);
                return true;
            }).catch(function (e) {
                hp.dataset.cuerpo = 'fallo';
                hp._cuerpo = null;   // «Reintentar» lo vuelve a pedir
                if (e === 'sesion') zdLinea(caja, 'dp-zd-fallo dp-cuerpo-estado', 'fa-exclamation-triangle', 'Tu sesión venció: recarga la página.');
                else {
                    zdLinea(caja, 'dp-zd-fallo dp-cuerpo-estado', 'fa-exclamation-triangle', 'No se pudieron traer los sobres anteriores.', true);
                    var b = caja.querySelector('[data-dp-zd-reintentar]');
                    if (b) { b.removeAttribute('data-dp-zd-reintentar'); b.setAttribute('data-dp-cuerpo-reintentar', ''); }
                }
                return false;
            }).finally(function () {
                if (reloj) clearTimeout(reloj);
                caja.removeAttribute('aria-busy');
            });
        return hp._cuerpo;
    }

    // ── La búsqueda se prepara al abrir el cajón: el servidor empieza a leer los soportes (una vez por caso) y aquí se ve cuánto
    //    va, preguntando cada 2 s hasta que termina. Si falla, no se dice nada: «Buscar» lee lo que falte, como siempre ──
    function preparar(hp) {
        var el = hp.querySelector('[data-dp-preparando]');
        if (!el || el.dataset.activo) return;
        el.dataset.activo = '1';
        var linea = function (icono, texto, clase) {
            el.innerHTML = '';
            el.className = 'dp-preparando' + (clase ? ' ' + clase : '');
            var i = document.createElement('i'); i.className = 'fa ' + icono; i.setAttribute('aria-hidden', 'true');
            el.appendChild(i); el.appendChild(document.createTextNode(' ' + texto));
            el.hidden = false;
        };
        (function pedir() {
            if (!document.body.contains(el)) return;   // el cajón se recargó (↻): el nuevo pregunta por su cuenta
            fetch(el.getAttribute('data-dp-preparando'), { credentials: 'same-origin', headers: { 'X-Requested-With': 'XMLHttpRequest' } })
                .then(function (r) { if (r.redirected || r.status !== 200) throw 'no'; return r.json(); })
                .then(function (e) {
                    if (!e || !e.total) { el.hidden = true; return; }
                    // Cada soporte leído dice qué es («Soporte» → «Receta»).
                    if (e.tipos) Object.keys(e.tipos).forEach(function (k) {
                        var b = hp.querySelector('[data-dp-doc="' + (window.CSS && CSS.escape ? CSS.escape(k) : k) + '"] [data-dp-tipo]');
                        if (b && b.textContent !== e.tipos[k]) b.textContent = e.tipos[k];
                    });
                    if (!e.terminada) {
                        linea('fa-spinner fa-spin', 'Preparando la búsqueda: ' + e.listos + ' de ' + e.total + ' documentos leídos…');
                        setTimeout(pedir, 2000);
                        return;
                    }
                    var sin = e.total - e.listos;
                    linea('fa-check', sin > 0 ? 'Documentos listos (' + sin + ' no se pudieron leer: se reintentan al buscar).'
                                              : 'Documentos listos: la búsqueda es inmediata.', 'is-listo');
                })
                .catch(function () { el.hidden = true; });
        })();
    }

    // ── Qué pasó con cada sobre anterior, de su ticket de Zendesk. NO se pide al abrir el caso (los chips no lo esperan): se
    //    pide al abrir el cajón, de a 3 sobres. Cada uno dice «Buscando…» mientras llega y, si falla, tiene su «Reintentar» ──
    function zdLinea(el, clase, icono, texto, reintentar) {
        el.innerHTML = '';
        var p = document.createElement('p');
        p.className = clase;
        var i = document.createElement('i'); i.className = 'fa ' + icono; i.setAttribute('aria-hidden', 'true');
        p.appendChild(i); p.appendChild(document.createTextNode(' ' + texto));
        if (reintentar) {
            var b = document.createElement('button');
            b.type = 'button'; b.className = 'dp-zd-reintentar'; b.setAttribute('data-dp-zd-reintentar', '');
            b.textContent = 'Reintentar';
            p.appendChild(document.createTextNode(' ')); p.appendChild(b);
        }
        el.appendChild(p);
    }
    function zdPedir(el, forzar) {
        el.setAttribute('data-estado', 'cargando');
        el.setAttribute('aria-busy', 'true');
        zdLinea(el, 'dp-zd-cargando', 'fa-spinner fa-spin', 'Buscando en Zendesk lo que pasó con este reembolso…');
        var ctl = window.AbortController ? new AbortController() : null;
        var reloj = ctl ? setTimeout(function () { ctl.abort(); }, 30000) : null;
        return fetch(el.getAttribute('data-dp-zd') + (forzar ? '&forzar=true' : ''), { credentials: 'same-origin', signal: ctl ? ctl.signal : undefined, headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (r) {
                if (r.redirected) throw 'sesion';
                if (r.status === 204) return null;
                if (r.status !== 200) throw 'fallo';
                return r.text();
            }).then(function (html) {
                el.setAttribute('data-estado', 'listo');
                if (html === null) zdLinea(el, 'dp-zd-vacio', 'fa-ticket', 'Este sobre no tiene ticket en Zendesk.');
                else el.innerHTML = html;
            }).catch(function (e) {
                el.setAttribute('data-estado', 'fallo');
                if (e === 'sesion') zdLinea(el, 'dp-zd-fallo', 'fa-exclamation-triangle', 'Tu sesión venció: recarga la página.');
                else zdLinea(el, 'dp-zd-fallo', 'fa-exclamation-triangle', 'No se pudo leer Zendesk para este sobre.', true);
            }).finally(function () {
                if (reloj) clearTimeout(reloj);
                el.removeAttribute('aria-busy');
                var hp = el.closest('.hp-docprev'); if (hp) avanceZd(hp);
            });
    }
    // La línea de arriba: cuántos sobres ya tienen lo de Zendesk y, al final, si alguno no respondió (con «Reintentar» para esos).
    function avanceZd(hp) {
        var el = hp.querySelector('[data-dp-avance-zd]');
        if (!el) return;
        var todos = hp.querySelectorAll('[data-dp-zd]'), n = todos.length, listos = 0, fallos = 0;
        if (n === 0) { el.hidden = true; return; }
        todos.forEach(function (x) { var e = x.getAttribute('data-estado'); if (e === 'listo') listos++; else if (e === 'fallo') fallos++; });
        var hecho = listos + fallos === n;
        el.innerHTML = '';
        el.className = 'dp-avance-linea' + (hecho ? (fallos ? ' is-fallo' : ' is-listo') : '');
        var i = document.createElement('i'); i.setAttribute('aria-hidden', 'true');
        i.className = 'fa ' + (hecho ? (fallos ? 'fa-exclamation-triangle' : 'fa-check') : 'fa-spinner fa-spin');
        el.appendChild(i);
        el.appendChild(document.createTextNode(' ' + (!hecho ? 'Trayendo de Zendesk: ' + (listos + fallos) + ' de ' + n + ' sobres…'
            : fallos ? 'Zendesk: ' + listos + ' de ' + n + ' sobres; ' + fallos + (fallos === 1 ? ' no respondió.' : ' no respondieron.')
            : 'Zendesk: listo, ' + n + (n === 1 ? ' sobre.' : ' sobres.'))));
        if (hecho && fallos) {
            var b = document.createElement('button');
            b.type = 'button'; b.className = 'dp-zd-reintentar'; b.setAttribute('data-dp-zd-reintentar-fallos', ''); b.textContent = 'Reintentar';
            el.appendChild(document.createTextNode(' ')); el.appendChild(b);
        }
        el.hidden = false;
    }
    // Todos a la vez, en dos idas que salen juntas: una con los sobres que se están viendo (hasta 6; al abrir, los de arriba:
    // mismo diagnóstico y los más nuevos), que vuelve primero, y otra con todos los demás. El servidor comprueba el caso una vez
    // por ida y lee los tickets de a 8 (pedirlos sobre por sobre volvía a comprobarlo en cada uno: 1,3–3 s por sobre). Los que
    // esperan dicen «en espera», sin rueda; la rueda es para los que van en una ida.
    function seVe(hp, el) {
        var c = hp.querySelector('.hp-cuerpo').getBoundingClientRect(), r = (el.closest('.dp-sobre') || el).getBoundingClientRect();
        return r.height > 0 && r.bottom > c.top && r.top < c.bottom;
    }
    function gestiones(hp, previo) {
        if (!hp || (hp.hidden && !previo)) return;
        var nuevos = Array.prototype.slice.call(hp.querySelectorAll('[data-dp-zd]:not([data-estado])'));
        if (nuevos.length === 0) return;
        nuevos.forEach(function (el) { el.setAttribute('data-estado', 'en-cola'); zdLinea(el, 'dp-zd-espera', 'fa-clock-o', 'Zendesk: en espera'); });
        avanceZd(hp);
        var primero = nuevos.filter(function (el) { return seVe(hp, el); }).slice(0, 6);
        if (primero.length === 0) primero = nuevos.slice(0, 6);
        var resto = nuevos.filter(function (el) { return primero.indexOf(el) < 0; });
        zdLote(hp, primero, previo);
        if (resto.length) zdLote(hp, resto, previo);
    }
    // Lo que no llegó en el adelanto (previo) no queda como fallo: vuelve a la cola y se pide al abrir el cajón, como siempre.
    function zdDevolver(el) { el.removeAttribute('data-estado'); el.innerHTML = ''; }
    function zdLote(hp, els, previo) {
        var base = hp.querySelector('[data-dp-gestiones]');
        if (!base) { els.forEach(function (el) { zdPedir(el, false); }); return; }
        els.forEach(function (el) {
            el.setAttribute('data-estado', 'cargando'); el.setAttribute('aria-busy', 'true');
            zdLinea(el, 'dp-zd-cargando', 'fa-spinner fa-spin', 'Buscando en Zendesk lo que pasó con este reembolso…');
        });
        var sobres = els.map(function (el) { return el.getAttribute('data-dp-zd-sobre'); });
        var ctl = window.AbortController ? new AbortController() : null;
        var reloj = ctl ? setTimeout(function () { ctl.abort(); }, 45000) : null;
        fetch(base.getAttribute('data-dp-gestiones') + '&sobres=' + encodeURIComponent(sobres.join(',')),
              { credentials: 'same-origin', signal: ctl ? ctl.signal : undefined, headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (r) {
                if (r.redirected) throw 'sesion';
                if (r.status !== 200) throw 'fallo';
                return r.text();
            }).then(function (html) {
                var t = document.createElement('template');
                t.innerHTML = html;
                els.forEach(function (el, i) {
                    var b = t.content.querySelector('[data-dp-zd-para="' + (window.CSS && CSS.escape ? CSS.escape(sobres[i]) : sobres[i]) + '"]');
                    var estado = b ? b.getAttribute('data-estado') : 'fallo';
                    if (estado === 'ok') { el.innerHTML = b.innerHTML; el.setAttribute('data-estado', 'listo'); }
                    else if (estado === 'sin-ticket') { el.setAttribute('data-estado', 'listo'); zdLinea(el, 'dp-zd-vacio', 'fa-ticket', 'Este sobre no tiene ticket en Zendesk.'); }
                    else if (previo) zdDevolver(el);
                    else { el.setAttribute('data-estado', 'fallo'); zdLinea(el, 'dp-zd-fallo', 'fa-exclamation-triangle', 'No se pudo leer Zendesk para este sobre.', true); }
                });
            }).catch(function (e) {
                els.forEach(function (el) {
                    if (previo && e !== 'sesion') { zdDevolver(el); return; }
                    el.setAttribute('data-estado', 'fallo');
                    if (e === 'sesion') zdLinea(el, 'dp-zd-fallo', 'fa-exclamation-triangle', 'Tu sesión venció: recarga la página.');
                    else zdLinea(el, 'dp-zd-fallo', 'fa-exclamation-triangle', 'No se pudo leer Zendesk para este sobre.', true);
                });
            }).finally(function () {
                if (reloj) clearTimeout(reloj);
                els.forEach(function (el) { el.removeAttribute('aria-busy'); });
                avanceZd(hp);
                // Lo devuelto a la cola, si el auditor ya abrió el cajón, se pide ahora (normal: con su «Reintentar» si falla).
                if (previo && !hp.hidden) gestiones(hp);
            });
    }

    // ── El nombre de M-Files de cada documento («NA-3023321-Sierra-ONC-80013396-2»): el cajón no lo espera. Se pide al abrirlo,
    //    en dos idas como Zendesk (primero los sobres que se ven), y cada tarjeta lo pone debajo de lo que es. Si no llega, queda
    //    el formato y el visor lo resuelve al abrir el documento ──
    function nombres(hp) {
        var base = hp.querySelector('[data-dp-nombres]');
        if (!base || base.dataset.pedidos) return;
        base.dataset.pedidos = '1';
        var porSobre = {};
        hp.querySelectorAll('[data-dp-doc]').forEach(function (b) {
            var s = b.getAttribute('data-dp-doc').split('|')[0];
            (porSobre[s] = porSobre[s] || []).push(b);
        });
        var sobres = Object.keys(porSobre);
        var primero = sobres.filter(function (s) { return seVe(hp, porSobre[s][0]); }).slice(0, 6);
        if (primero.length === 0) primero = sobres.slice(0, 6);
        var resto = sobres.filter(function (s) { return primero.indexOf(s) < 0; });
        [primero, resto].forEach(function (lote) {
            if (lote.length === 0) return;
            fetch(base.getAttribute('data-dp-nombres') + '&sobres=' + encodeURIComponent(lote.join(',')),
                  { credentials: 'same-origin', headers: { 'X-Requested-With': 'XMLHttpRequest' } })
                .then(function (r) { if (r.redirected || r.status !== 200) throw 'no'; return r.json(); })
                .then(function (n) { Object.keys(n || {}).forEach(function (k) { ponerNombre(hp, k, n[k]); }); })
                .catch(function () { });
        });
    }
    function ponerNombre(hp, clave, nombre) {
        hp.querySelectorAll('[data-dp-doc="' + (window.CSS && CSS.escape ? CSS.escape(clave) : clave) + '"]').forEach(function (b) {
            var s = b.querySelector('[data-dp-nombre]');
            if (s) s.textContent = nombre + ' · ' + s.getAttribute('data-formato');
            var ext = (b.getAttribute('data-nombre') || '').split('.').pop();
            b.setAttribute('data-nombre', /\.[A-Za-z0-9]+$/.test(nombre) ? nombre : nombre + '.' + ext);
            b.title = 'Abrir en el visor: ' + nombre;
        });
    }

    // ── Al abrir el caso, el cajón se llena POR DETRÁS (un momento después, para no competir con lo que se ve): lo de adentro
    //    (sobres y soportes de M-Files, con su lectura) y lo de Zendesk de cada sobre. Al abrirlo ya está, o casi. Si algo falla,
    //    no se dice nada aquí: al abrir el cajón se pide como siempre y, si vuelve a fallar, ahí sale «Reintentar» ──
    function adelantar(hp) {
        setTimeout(function () {
            if (!document.body.contains(hp) || hp.dataset.cuerpo) return;
            cuerpo(hp).then(function (ok) { if (ok && hp.hidden) gestiones(hp, true); });
        }, 2500);
    }

    function cargar(forzar, boton) {
        var lugar = document.querySelector('[data-docprev-slot="chip"]');
        if (!lugar || !url) return;
        if (boton) {
            var abierto = document.getElementById(ID);
            if (boton.getAttribute('aria-busy') === 'true' || (abierto && abierto.getAttribute('aria-busy') === 'true')) return;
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
                // Sin paciente identificado no hay a quién buscarle sobres: se dice, no se oculta.
                if (!html) { if (viejo) viejo.remove(); pestanaLateral(null); estado(lugar, 'sinPaciente'); return; }
                var t = document.createElement('template');
                t.innerHTML = html;
                var chip = t.content.querySelector('[data-docprev="chip"]');
                var nuevo = t.content.querySelector('[data-docprev="panel"] > .hp');
                if (chip) { lugar.innerHTML = chip.innerHTML; conReconsultar(lugar); }
                // Sin cajón (no debería pasar: sin sobres también llega uno que lo dice): si había uno de antes, se quita.
                if (!nuevo) { if (viejo) viejo.remove(); pestanaLateral(null); return; }
                if (viejo) {
                    if (viejo.classList.contains('is-abierto')) { nuevo.hidden = false; nuevo.classList.add('is-abierto'); nuevo.dataset.listo = '1'; }
                    if (viejo.classList.contains('is-ancho')) nuevo.classList.add('is-ancho');
                    viejo.replaceWith(nuevo);
                } else document.body.appendChild(nuevo);
                vigilar(nuevo);
                // Si el cajón estaba abierto (↻ desde adentro), lo de adentro se vuelve a pedir ya; si no, se adelanta por detrás.
                if (!nuevo.hidden) cuerpo(nuevo);
                else adelantar(nuevo);
                pestanaLateral(nuevo);
                document.querySelectorAll('[data-hist-abrir="' + ID + '"]').forEach(function (x) { x.setAttribute('aria-expanded', nuevo.classList.contains('is-abierto') ? 'true' : 'false'); });
            }).catch(function (e) {
                if (!boton) { lugar.innerHTML = ''; estado(lugar, e === 'sesion' ? 'sesion' : 'fallo'); }
            }).finally(function () {
                if (reloj) clearTimeout(reloj);
                if (boton) { boton.removeAttribute('aria-busy'); var g = boton.querySelector('.fa'); if (g) g.classList.remove('fa-spin'); }
            });
    }

    // ── Buscar en reembolsos anteriores: uno o varios documentos que faltan. Se marcan (atajos, los propios o los «Falta: …» del
    //    dictamen) y SOLO se busca al pulsar «Buscar». El servidor lee cada documento una vez (la primera búsqueda tarda; las
    //    siguientes, no) y busca por sus palabras; la IA, solo si el auditor la pide sobre ese resultado. Cada hallazgo se
    //    abre desde su miniatura y se puede agregar al caso ──
    function token() { var t = document.querySelector('input[name=__RequestVerificationToken]'); return t ? t.value : ''; }
    function aviso(lugar, texto, clase) {
        lugar.innerHTML = '';
        var p = document.createElement('p');
        p.className = clase; p.setAttribute('role', 'status');
        if (clase === 'dp-res-cargando') { var i = document.createElement('i'); i.className = 'fa fa-spinner fa-spin'; i.setAttribute('aria-hidden', 'true'); p.appendChild(i); p.appendChild(document.createTextNode(' ')); }
        p.appendChild(document.createTextNode(texto));
        lugar.appendChild(p);
    }
    function marcados(hp) {
        return Array.prototype.map.call(hp.querySelectorAll('[data-dp-pedidos] [data-dp-q][aria-pressed="true"]'), function (b) { return b.getAttribute('data-dp-q'); });
    }
    function buscando(hp) { return hp.getAttribute('aria-busy') === 'true'; }
    // «Buscar» dice cuántos van y se habilita con algo marcado o escrito; mientras busca, dice «Buscando…» y no se puede pulsar.
    // «Limpiar» aparece cuando hay algo que limpiar: lo marcado, lo escrito o un resultado.
    function refrescar(hp) {
        var btn = hp.querySelector('[data-dp-buscar-btn]');
        var limpiar = hp.querySelector('[data-dp-limpiar]');
        var input = hp.querySelector('.dp-buscar-q');
        var ocupado = buscando(hp);
        var n = marcados(hp).length;
        var escrito = !!(input && input.value.trim());
        if (btn) {
            btn.disabled = ocupado || (n === 0 && !escrito);
            var ico = btn.querySelector('.fa'); if (ico) ico.className = 'fa ' + (ocupado ? 'fa-spinner fa-spin' : 'fa-search');
            btn.lastChild.textContent = ocupado ? ' Buscando…' : n > 1 ? ' Buscar ' + n : ' Buscar';
        }
        // Oculto pero en su lugar: si apareciera de la nada, «Buscar» se correría y el clic caería en «Limpiar».
        if (limpiar) limpiar.classList.toggle('is-oculto', ocupado || (n === 0 && !escrito && !hp.querySelector('[data-dp-resultados] > *')));
    }
    // Mientras busca no se toca nada de la búsqueda (los atajos, el campo, «Agregar», «Buscar con IA», ↻): así no se busca dos veces
    // ni se cambia lo que se está buscando.
    function bloquear(hp, si) {
        if (si) hp.setAttribute('aria-busy', 'true'); else hp.removeAttribute('aria-busy');
        var sec = hp.querySelector('.dp-buscar'); if (sec) sec.classList.toggle('is-buscando', si);
        hp.querySelectorAll('[data-dp-pedidos] [data-dp-q], .dp-buscar-q, [data-dp-mas], [data-dp-ia], [data-docprev-reconsultar]').forEach(function (el) { el.disabled = si; });
        refrescar(hp);
    }
    // Un pedido propio (lo que escribió el auditor o un «Falta: …» del dictamen): un atajo más, marcado, que se quita al desmarcarlo.
    function agregarPropio(hp, texto) {
        texto = (texto || '').trim();
        var lista = hp.querySelector('[data-dp-pedidos]');
        if (!texto || !lista) return;
        var ya = Array.prototype.filter.call(lista.querySelectorAll('[data-dp-q]'), function (b) { return b.getAttribute('data-dp-q').toLowerCase() === texto.toLowerCase(); })[0];
        if (ya) { ya.setAttribute('aria-pressed', 'true'); refrescar(hp); return; }
        var b = document.createElement('button');
        b.type = 'button'; b.className = 'is-propio'; b.setAttribute('data-dp-q', texto); b.setAttribute('aria-pressed', 'true');
        b.title = 'Quitar de la búsqueda';
        b.appendChild(document.createTextNode(texto.length > 70 ? texto.slice(0, 70) + '…' : texto));
        var x = document.createElement('i'); x.className = 'fa fa-times'; x.setAttribute('aria-hidden', 'true');
        b.appendChild(document.createTextNode(' ')); b.appendChild(x);
        lista.appendChild(b);
        refrescar(hp);
    }

    // El avance: qué se busca, en qué va y cuánto lleva, con «Cancelar». El servidor no avisa cuántos documentos lleva leídos:
    // lo que se ve es la etapa y el tiempo, no un porcentaje inventado.
    function progreso(res, pedidos, conIa, cancelar) {
        res.innerHTML = '';
        var caja = document.createElement('div');
        caja.className = 'dp-progreso' + (conIa ? ' is-ia' : '');
        var barra = document.createElement('div'); barra.className = 'dp-progreso-barra'; barra.setAttribute('aria-hidden', 'true');
        barra.appendChild(document.createElement('span'));
        var que = document.createElement('p'); que.className = 'dp-progreso-que';
        var b = document.createElement('b');
        b.textContent = (conIa ? 'Buscando con IA ' : 'Buscando ') + (pedidos.length === 1 ? '1 documento' : pedidos.length + ' documentos') + ': ';
        que.appendChild(b); que.appendChild(document.createTextNode(pedidos.join(' · ')));
        var paso = document.createElement('p'); paso.className = 'dp-progreso-paso'; paso.setAttribute('role', 'status');
        var pie = document.createElement('p'); pie.className = 'dp-progreso-pie';
        var seg = document.createElement('span'); seg.className = 'dp-progreso-seg'; seg.setAttribute('aria-hidden', 'true');
        var c = document.createElement('button'); c.type = 'button'; c.className = 'dp-cancelar'; c.textContent = 'Cancelar';
        c.addEventListener('click', function () { c.disabled = true; c.textContent = 'Cancelando…'; cancelar(); });
        pie.appendChild(seg); pie.appendChild(c);
        caja.appendChild(barra); caja.appendChild(que); caja.appendChild(paso); caja.appendChild(pie);
        res.appendChild(caja);
        var etapas = conIa
            ? ['La IA está leyendo los documentos de sus sobres…', 'La IA está decidiendo cuál sirve para cada documento que buscas…']
            : ['Leyendo los documentos de sus sobres…', 'La primera vez tarda hasta un minuto: cada documento se lee una sola vez y queda guardado para las siguientes búsquedas.'];
        var t0 = Date.now(), etapa = -1;
        function tic() {
            var s = Math.floor((Date.now() - t0) / 1000);
            seg.textContent = s + ' s';
            var e = s < 6 ? 0 : 1;
            if (e !== etapa) { etapa = e; paso.textContent = etapas[e]; }
        }
        tic();
        var id = setInterval(tic, 1000);
        return { parar: function () { clearInterval(id); } };
    }

    // Pasa el resultado en pantalla a «Búsquedas guardadas» (cerrado, el más nuevo arriba): limpiar o volver a buscar no lo pierde.
    // En la base ya quedó al buscar; si no se pudo guardar (la app local no escribe), se ve aquí hasta que se cierre la ficha.
    function archivar(hp) {
        var res = hp.querySelector('[data-dp-resultados]');
        if (!res) return;
        var r = res.querySelector('[data-dp-res]');
        var caja = hp.querySelector('[data-dp-guardadas]');
        var lista = hp.querySelector('[data-dp-guardadas-lista]');
        if (r && caja && lista) {
            var d = document.createElement('details'); d.className = 'dp-guardada';
            var s = document.createElement('summary');
            var f = document.createElement('b'); f.textContent = r.getAttribute('data-dp-fecha') || '';
            s.appendChild(f); s.appendChild(document.createTextNode(' · ' + (r.getAttribute('data-dp-resumen') || '')));
            if (r.getAttribute('data-dp-guardada') !== '1') {
                var no = document.createElement('span'); no.className = 'dp-guardada-no'; no.textContent = ' · no se guardó en el caso';
                s.appendChild(no);
            }
            d.appendChild(s);
            ['data-dp-res', 'data-dp-guardada', 'data-dp-fecha', 'data-dp-resumen'].forEach(function (a) { r.removeAttribute(a); });
            r.querySelectorAll('.dp-ia, .dp-res-guardada').forEach(function (x) { x.remove(); });
            d.appendChild(r);
            lista.insertBefore(d, lista.firstChild);
            var n = caja.querySelector('[data-dp-guardadas-n]'); if (n) n.textContent = String(lista.querySelectorAll('.dp-guardada').length);
            caja.hidden = false;
        }
        res.innerHTML = '';
    }
    // «Limpiar»: la búsqueda vuelve a como al abrir (nada marcado, sin lo escrito ni los propios) y el resultado pasa a «Búsquedas guardadas».
    function limpiar(hp) {
        if (buscando(hp)) return;
        archivar(hp);
        hp.querySelectorAll('[data-dp-pedidos] [data-dp-q]').forEach(function (b) { if (b.classList.contains('is-propio')) b.remove(); else b.setAttribute('aria-pressed', 'false'); });
        var input = hp.querySelector('.dp-buscar-q'); if (input) input.value = '';
        hp._ultimos = null;
        refrescar(hp);
        var primero = hp.querySelector('[data-dp-pedidos] [data-dp-q]'); if (primero) primero.focus();
    }

    // conIa: repetir con la IA la última búsqueda (por palabras), los mismos pedidos. Si ya hay una en curso, no hace nada.
    function buscar(hp, conIa) {
        if (buscando(hp)) return;
        var res = hp.querySelector('[data-dp-resultados]');
        var input = hp.querySelector('.dp-buscar-q');
        if (!conIa && input && input.value.trim()) { agregarPropio(hp, input.value); input.value = ''; }
        var pedidos = conIa ? (hp._ultimos || []) : marcados(hp);
        if (!res || pedidos.length === 0) return;
        hp._ultimos = pedidos;
        archivar(hp);
        bloquear(hp, true);
        var ctl = window.AbortController ? new AbortController() : null;
        var cancelado = false;
        var avance = progreso(res, pedidos, conIa, function () { cancelado = true; if (ctl) ctl.abort(); });
        var reloj = ctl ? setTimeout(function () { ctl.abort(); }, 120000) : null;
        fetch(hp.getAttribute('data-docprev-buscar-url'), {
            method: 'POST', credentials: 'same-origin', signal: ctl ? ctl.signal : undefined,
            headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token(), 'X-Requested-With': 'XMLHttpRequest' },
            body: JSON.stringify({ caseCode: hp.getAttribute('data-docprev-case'), pedidos: pedidos, conIa: !!conIa })
        }).then(function (r) {
            if (r.redirected) throw 'sesion';
            if (r.status === 204) return '';
            if (r.status !== 200) throw 'fallo';
            return r.text();
        }).then(function (html) {
            avance.parar();
            if (!html) { aviso(res, 'No hay sobres anteriores con documentos.', 'dp-res-nada'); return; }
            res.innerHTML = html;
            portadas(hp);
        }).catch(function (e) {
            avance.parar();
            aviso(res, cancelado ? 'Búsqueda cancelada.'
                     : e === 'sesion' ? 'Tu sesión venció: recarga la página.'
                     : 'No se pudo buscar: vuelve a intentar (lo ya leído queda guardado).', 'dp-res-nada');
        }).finally(function () {
            if (reloj) clearTimeout(reloj);
            bloquear(hp, false);
        });
    }

    // «Agregar al caso»: trae el documento a los del caso (con su OCR). Al terminar, el botón dice que ya está.
    function agregar(hp, boton) {
        if (boton.getAttribute('aria-busy') === 'true') return;
        boton.setAttribute('aria-busy', 'true');
        var txt = boton.lastChild; var antes = txt.textContent; txt.textContent = ' Agregando…';
        fetch(hp.getAttribute('data-docprev-agregar-url'), {
            method: 'POST', credentials: 'same-origin',
            headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token(), 'X-Requested-With': 'XMLHttpRequest' },
            body: JSON.stringify({ caseCode: hp.getAttribute('data-docprev-case'), sobre: boton.getAttribute('data-sobre'), n: parseInt(boton.getAttribute('data-n'), 10) || 0,
                                   adjunto: parseInt(boton.getAttribute('data-adjunto') || '0', 10) || null })
        }).then(function (r) { if (r.redirected) throw 'sesion'; return r.json(); })
          .then(function (j) {
              var nota = document.createElement('span');
              nota.className = j.ok ? 'dp-hit-agregado' : 'dp-hit-error';
              nota.textContent = j.ok ? (j.mensaje || 'Agregado al caso.') : (j.error || 'No se pudo agregar.');
              if (j.ok) boton.replaceWith(nota);
              else { txt.textContent = antes; boton.removeAttribute('aria-busy'); (boton.parentNode.querySelector('.dp-hit-error') || boton.parentNode.appendChild(nota)).textContent = nota.textContent; }
          }).catch(function (e) {
              txt.textContent = antes; boton.removeAttribute('aria-busy');
              var n = boton.parentNode.querySelector('.dp-hit-error') || boton.parentNode.appendChild(document.createElement('span'));
              n.className = 'dp-hit-error'; n.textContent = e === 'sesion' ? 'Tu sesión venció: recarga la página.' : 'No se pudo agregar: vuelve a intentar.';
          });
    }

    // Desde el «Falta: …» del dictamen: abre el cajón con los marcados como pedidos y busca. Si el cajón todavía no llegó, espera.
    function nota(boton, texto) {
        var n = boton.parentNode.querySelector('.aud-falta-nota') || document.createElement('span');
        n.className = 'aud-falta-nota'; n.textContent = texto;
        boton.parentNode.appendChild(n);
    }
    function buscarDesdeDictamen(boton, pedidos, intentos) {
        var hp = document.getElementById(ID);
        if (!hp) {
            var lugar = document.querySelector('[data-docprev-slot="chip"]');
            var cargando = lugar && lugar.querySelector('.aud-visa-estado-carga .fa-spin');
            if (cargando && intentos < 30) { setTimeout(function () { buscarDesdeDictamen(boton, pedidos, intentos + 1); }, 1000); return; }
            // No llegó el cajón: o no hay sobres, o no se pudieron leer (el chip lo dice, con «Reintentar»).
            var fallo = lugar && lugar.querySelector('.aud-hist-reintentar');
            nota(boton, fallo ? ' No se pudieron leer los sobres anteriores: usa «Reintentar» en su chip y vuelve a buscar.'
                              : ' El paciente no tiene otros sobres: ni en los 12 meses antes de este ni después.');
            return;
        }
        if (hp.getAttribute('data-docprev-total') === '0') { nota(boton, ' El paciente no tiene otros sobres: ni en los 12 meses antes de este ni después.'); return; }
        var abrir = function () { if (hp.hidden) { var abre = document.querySelector('[data-hist-abrir="' + ID + '"]'); if (abre) abre.click(); } };
        // Lo de adentro del cajón llega al abrirlo: se espera a que esté (o se dice que no se pudo traer).
        var listo = cuerpo(hp);
        abrir();
        listo.then(function (ok) {
            if (!ok) { nota(boton, ' No se pudieron traer los sobres anteriores: usa «Reintentar» en su cajón y vuelve a buscar.'); return; }
            // Ya hay una búsqueda en curso: no se cambia lo que se está buscando.
            if (buscando(hp)) { nota(boton, ' Ya hay una búsqueda en curso: espera a que termine.'); return; }
            var vieja = boton.parentNode.querySelector('.aud-falta-nota'); if (vieja) vieja.remove();
            // Lo marcado en el dictamen reemplaza lo que hubiera marcado en el cajón.
            hp.querySelectorAll('[data-dp-pedidos] [data-dp-q]').forEach(function (b) { if (b.classList.contains('is-propio')) b.remove(); else b.setAttribute('aria-pressed', 'false'); });
            pedidos.forEach(function (p) { agregarPropio(hp, p); });
            var c = hp.querySelector('.hp-cuerpo'); if (c) c.scrollTop = 0;
            buscar(hp);
        });
    }

    document.addEventListener('click', function (e) {
        if (!e.target.closest) return;
        var b = e.target.closest('.hp-docprev [data-docprev-reconsultar]');
        if (b) { if (!buscando(b.closest('.hp-docprev'))) cargar(true, b); return; }
        var hp = e.target.closest('.hp-docprev');
        var atajo = e.target.closest('.hp-docprev [data-dp-pedidos] [data-dp-q]');
        if (atajo) {
            // Marcar o desmarcar: no busca. Un pedido propio desmarcado se quita.
            if (buscando(hp)) return;
            var si = atajo.getAttribute('aria-pressed') !== 'true';
            if (!si && atajo.classList.contains('is-propio')) atajo.remove(); else atajo.setAttribute('aria-pressed', si ? 'true' : 'false');
            refrescar(hp); return;
        }
        if (e.target.closest('.hp-docprev [data-dp-mas]')) {
            var input = hp.querySelector('.dp-buscar-q');
            if (input && !buscando(hp)) { agregarPropio(hp, input.value); input.value = ''; input.focus(); }
            return;
        }
        if (e.target.closest('.hp-docprev [data-dp-limpiar]')) { limpiar(hp); return; }
        var rc = e.target.closest('.hp-docprev [data-dp-cuerpo-reintentar]');
        if (rc) { cuerpo(hp); return; }
        if (e.target.closest('.hp-docprev [data-dp-zd-reintentar-fallos]')) {
            hp.querySelectorAll('[data-dp-zd][data-estado="fallo"]').forEach(function (x) { x.removeAttribute('data-estado'); });
            gestiones(hp); return;
        }
        var rz = e.target.closest('.hp-docprev [data-dp-zd-reintentar]');
        if (rz) { var zd = rz.closest('[data-dp-zd]'); if (zd && zd.getAttribute('aria-busy') !== 'true') zdPedir(zd, true); return; }
        var ag = e.target.closest('.hp-docprev [data-dp-agregar]');
        if (ag) { agregar(hp, ag); return; }
        if (e.target.closest('.hp-docprev [data-dp-ia]')) { buscar(hp, true); return; }
        var faltas = e.target.closest('[data-dp-buscar-faltas]');
        if (faltas) {
            var caja = faltas.closest('[data-dp-faltas]');
            var lista = Array.prototype.map.call(caja.querySelectorAll('[data-dp-falta]:checked'), function (c) { return c.getAttribute('data-dp-falta'); });
            if (lista.length === 0) {
                var n = caja.querySelector('.aud-falta-nota') || caja.appendChild(document.createElement('span'));
                n.className = 'aud-falta-nota'; n.textContent = ' Marca al menos uno.';
                return;
            }
            buscarDesdeDictamen(faltas, lista, 0);
        }
    });
    // «Buscar» (o Enter en el campo): solo aquí se busca.
    document.addEventListener('submit', function (e) {
        var f = e.target.closest ? e.target.closest('.hp-docprev [data-dp-form]') : null;
        if (!f) return;
        e.preventDefault();
        buscar(f.closest('.hp-docprev'));
    });
    // Escribir en el campo habilita «Buscar» (y «Limpiar») aunque no se haya marcado nada.
    document.addEventListener('input', function (e) {
        var i = e.target.closest ? e.target.closest('.hp-docprev .dp-buscar-q') : null;
        if (i) refrescar(i.closest('.hp-docprev'));
    });

    // «Ver completo»: los textos de Zendesk van enteros; los largos se muestran en 5 líneas y este botón los abre (o muestra la
    // nota entera bajo el renglón que se encontró). Lo registra el primero de los dos cajones que cargue (Sobres anteriores, Quejas).
    if (!window.__zdVerCompleto) {
        window.__zdVerCompleto = true;
        document.addEventListener('click', function (e) {
            var b = e.target.closest ? e.target.closest('[data-zd-ver]') : null;
            if (!b) return;
            var t = b.previousElementSibling;
            if (!t) return;
            var abrir = b.getAttribute('aria-expanded') !== 'true';
            if (t.hasAttribute('data-zd-oculto')) t.hidden = !abrir; else t.classList.toggle('is-abierto', abrir);
            b.setAttribute('aria-expanded', abrir ? 'true' : 'false');
            if (!b.getAttribute('data-zd-texto')) b.setAttribute('data-zd-texto', b.textContent);
            b.textContent = abrir ? 'Ver menos' : b.getAttribute('data-zd-texto');
        });
    }

    document.addEventListener('DOMContentLoaded', function () {
        var marca = document.querySelector('[data-docprevios-url]');
        if (!marca) return;
        url = marca.getAttribute('data-docprevios-url');
        cargar(false);
    });
})();
