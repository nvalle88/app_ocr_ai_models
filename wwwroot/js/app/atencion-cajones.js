// Atención al cliente — los cajones propios del módulo (reembolsos, autorizaciones, citas médicas).
// Hacen lo mismo que los de Auditoría (aud-quejas.js, aud-visacion.js…), con una sola pieza para todos:
//   · cada marca [data-atn-cajon] de la ficha dice de dónde se pide (data-url), en qué lugar va su chip (data-slot), el id de su
//     cajón (data-id) y cómo es su pestaña de la izquierda (data-icono, data-nombre, data-orden);
//   · al abrir la ficha se piden EN SEGUNDO PLANO: mientras llegan, el chip lo dice (data-cargando); si la fuente falla,
//     «Reintentar»; si esa parte no está activa (204), el chip lo dice;
//   · la respuesta trae [data-atn=chip] y [data-atn=panel] > .hp: el chip va a su lugar, el cajón al <body> y la pestaña a
//     .aud-tabs. Abrir y cerrar (Esc incluido) lo hace aud-historial.js, como con todos los cajones.
// Dentro del cajón: buscar ([data-atn-buscar]) y ver solo un grupo ([data-atn-filtro]) sobre las tarjetas [data-atn-item];
// las miniaturas ([data-atn-portada], [data-atn-foto]) y lo de Zendesk de cada sobre ([data-atn-zd]) se piden cuando la
// tarjeta se ve, de a 3.
(function () {
    'use strict';
    var CABECERAS = { 'X-Requested-With': 'XMLHttpRequest' };

    function plano(s) { return (s || '').toLowerCase().normalize('NFD').replace(/[̀-ͯ]/g, ''); }

    function estado(lugar, marca, clave, reintentar) {
        lugar.innerHTML = '';
        var titulo = marca.getAttribute('data-titulo') || 'Esta parte';
        var m = {
            cargando: { tono: 'muted', icono: 'fa-spinner fa-spin', texto: marca.getAttribute('data-cargando') || 'Consultando…' },
            fallo: { tono: 'warn', icono: 'fa-exclamation-triangle', texto: titulo + ': la fuente no respondió' },
            apagado: { tono: 'muted', icono: 'fa-power-off', texto: titulo + ': no está activa en este ambiente' },
            sesion: { tono: 'warn', icono: 'fa-exclamation-triangle', texto: 'Tu sesión venció: recarga la página' }
        }[clave];
        var s = document.createElement('span');
        s.className = 'aud-visa-estado-carga aud-hist-estado aud-chip-' + m.tono;
        s.setAttribute('role', 'status');
        var i = document.createElement('i');
        i.className = 'fa ' + m.icono;
        i.setAttribute('aria-hidden', 'true');
        s.appendChild(i);
        s.appendChild(document.createTextNode(' ' + m.texto));
        if (clave === 'fallo' && reintentar) {
            var b = document.createElement('button');
            b.type = 'button';
            b.className = 'aud-hist-reintentar';
            b.textContent = 'Reintentar';
            b.addEventListener('click', reintentar);
            s.appendChild(document.createTextNode(' · '));
            s.appendChild(b);
        }
        lugar.appendChild(s);
    }

    // La pestaña de la izquierda: el número es cuántos hay; ámbar si hay algo abierto o pendiente.
    function pestana(marca, hp) {
        var tabs = document.querySelector('.aud-tabs'), id = marca.getAttribute('data-id');
        if (!tabs) return;
        var vieja = tabs.querySelector('[data-atn-pestana="' + id + '"]');
        if (vieja) vieja.remove();
        if (!hp) return;
        var b = document.createElement('button');
        b.type = 'button';
        b.className = 'aud-reopen is-visible';
        b.setAttribute('data-atn-pestana', id);
        b.setAttribute('data-orden', marca.getAttribute('data-orden') || '20');
        b.style.order = marca.getAttribute('data-orden') || '20';   // su lugar entre las pestañas de Auditoría (que se ordenan con «order»)
        b.setAttribute('data-hist-abrir', id);
        b.setAttribute('aria-controls', id);
        b.setAttribute('aria-expanded', hp.classList.contains('is-abierto') ? 'true' : 'false');
        b.title = marca.getAttribute('data-titulo') || '';
        var i = document.createElement('i');
        i.className = 'fa ' + (marca.getAttribute('data-icono') || 'fa-folder-o');
        i.setAttribute('aria-hidden', 'true');
        b.appendChild(i);
        b.appendChild(document.createTextNode(' ' + (marca.getAttribute('data-nombre') || '')));
        var total = parseInt(hp.getAttribute('data-atn-total') || '0', 10);
        if (total > 0) {
            var badge = document.createElement('span');
            badge.className = 'hp-tab-badge aud-visa-badge' + (hp.getAttribute('data-atn-aviso') === '0' ? ' is-quieto' : '');
            badge.textContent = String(total);
            b.appendChild(badge);
        }
        tabs.appendChild(b);
    }

    // ── Lo de adentro: se pide cuando se ve ─────────────────────────────────────────────────────────────
    var cola = [], activos = 0;
    function siguiente() {
        while (activos < 3 && cola.length) {
            activos++;
            cola.shift()().then(function () { activos--; siguiente(); });
        }
    }
    function linea(el, clase, icono, texto, reintentar) {
        el.innerHTML = '';
        var p = document.createElement('p');
        p.className = clase;
        var i = document.createElement('i');
        i.className = 'fa ' + icono;
        i.setAttribute('aria-hidden', 'true');
        p.appendChild(i);
        p.appendChild(document.createTextNode(' ' + texto));
        if (reintentar) {
            var b = document.createElement('button');
            b.type = 'button';
            b.className = 'dp-zd-reintentar';
            b.textContent = 'Reintentar';
            b.addEventListener('click', reintentar);
            p.appendChild(document.createTextNode(' '));
            p.appendChild(b);
        }
        el.appendChild(p);
    }
    function zendesk(el, forzar) {
        el.setAttribute('data-estado', 'cargando');
        linea(el, 'dp-zd-cargando', 'fa-spinner fa-spin', el.getAttribute('data-atn-cargando') || 'Buscando en Zendesk lo que pasó…');
        return fetch(el.getAttribute('data-atn-zd') + (forzar ? '&forzar=true' : ''), { credentials: 'same-origin', headers: CABECERAS })
            .then(function (r) {
                if (r.redirected) throw 'sesion';
                if (r.status === 204) return '';
                if (r.status !== 200) throw 'fallo';
                return r.text();
            })
            .then(function (html) {
                el.setAttribute('data-estado', 'listo');
                // El HTML viene de Nexus (vista Razor, con todo escapado en el servidor).
                if (html) el.innerHTML = html;
                else if (el.getAttribute('data-atn-vacio')) linea(el, 'dp-zd-vacio', 'fa-info-circle', el.getAttribute('data-atn-vacio'));
                else el.innerHTML = '';
            })
            .catch(function (e) {
                el.setAttribute('data-estado', 'fallo');
                if (e === 'sesion') { linea(el, 'dp-zd-fallo', 'fa-exclamation-triangle', 'Tu sesión venció: recarga la página.'); return; }
                linea(el, 'dp-zd-fallo', 'fa-exclamation-triangle', el.getAttribute('data-atn-cargando') ? 'La fuente no respondió.' : 'No se pudo leer Zendesk.', function () {
                    cola.push(function () { return zendesk(el, true); });
                    siguiente();
                });
            });
    }
    function miniatura(el) {
        var listo = function (src) { el.style.backgroundImage = 'url("' + src + '")'; el.classList.add('is-lista'); };
        var foto = el.getAttribute('data-atn-foto');
        if (foto) { var img = new Image(); img.onload = function () { listo(foto); }; img.src = foto; return; }
        if (window.StPdfViewer && StPdfViewer.portada)
            StPdfViewer.portada(el.getAttribute('data-atn-portada'), 96).then(function (src) { if (src) listo(src); }).catch(function () { });
    }
    function alVerse(hp) {
        var cuerpo = hp.querySelector('.hp-cuerpo');
        var pendientes = hp.querySelectorAll('[data-atn-zd]:not([data-estado]), [data-atn-portada]:not([data-vista]), [data-atn-foto]:not([data-vista])');
        if (!pendientes.length) return;
        var ver = function (el) {
            if (el.hasAttribute('data-atn-zd')) {
                if (el.getAttribute('data-estado')) return;
                el.setAttribute('data-estado', 'en-cola');
                cola.push(function () { return zendesk(el, false); });
                siguiente();
            } else if (!el.getAttribute('data-vista')) { el.setAttribute('data-vista', '1'); miniatura(el); }
        };
        if (!window.IntersectionObserver) { pendientes.forEach(ver); return; }
        var obs = new IntersectionObserver(function (vistas) {
            vistas.forEach(function (v) { if (v.isIntersecting) { obs.unobserve(v.target); ver(v.target); } });
        }, { root: cuerpo, rootMargin: '300px 0px' });
        pendientes.forEach(function (el) { obs.observe(el); });
    }
    function vigilar(hp) {
        if (!window.MutationObserver || hp.dataset.atnVigilado) return;
        hp.dataset.atnVigilado = '1';
        new MutationObserver(function () { if (!hp.hidden) alVerse(hp); }).observe(hp, { attributes: true, attributeFilter: ['hidden'] });
    }

    // ── Buscar y ver solo un grupo ──────────────────────────────────────────────────────────────────────
    function filtrar(hp) {
        var q = plano((hp.querySelector('[data-atn-buscar]') || {}).value).split(/\s+/).filter(Boolean);
        var grupos = [].slice.call(hp.querySelectorAll('[data-atn-filtro][aria-pressed="true"]')).map(function (b) { return b.getAttribute('data-atn-filtro'); });
        var ven = 0, items = hp.querySelectorAll('[data-atn-item]');
        items.forEach(function (el) {
            if (!el.hasAttribute('data-atn-texto')) el.setAttribute('data-atn-texto', plano(el.textContent));
            var texto = el.getAttribute('data-atn-texto'), suyos = (el.getAttribute('data-atn-grupos') || '').split(' ');
            var ok = q.every(function (p) { return texto.indexOf(p) >= 0; }) && grupos.every(function (g) { return suyos.indexOf(g) >= 0; });
            el.hidden = !ok;
            if (ok) ven++;
        });
        var sin = hp.querySelector('[data-atn-sin]');
        if (sin) sin.hidden = ven > 0 || items.length === 0;
        alVerse(hp);
    }
    document.addEventListener('input', function (ev) {
        var b = ev.target.closest ? ev.target.closest('.hp-atn [data-atn-buscar]') : null;
        if (b) filtrar(b.closest('.hp'));
    });
    document.addEventListener('click', function (ev) {
        if (!ev.target.closest) return;
        var f = ev.target.closest('.hp-atn [data-atn-filtro]');
        if (f) {
            f.setAttribute('aria-pressed', f.getAttribute('aria-pressed') === 'true' ? 'false' : 'true');
            filtrar(f.closest('.hp'));
            return;
        }
        var r = ev.target.closest('.hp-atn [data-atn-reconsultar]');
        if (r) {
            var marca = document.querySelector('[data-atn-cajon][data-id="' + r.closest('.hp').id + '"]');
            if (marca && r.getAttribute('aria-busy') !== 'true') cargar(marca, true, r);
        }
    });

    // ── Los buscadores de los cajones (red, tarifario, vademécum, correlaciones): el formulario pide sus resultados y los pone
    //    debajo. data-atn-red = la acción; data-atn-cargando = lo que se dice mientras busca.
    document.addEventListener('submit', function (ev) {
        var form = ev.target.closest ? ev.target.closest('form[data-atn-red]') : null;
        if (!form) return;
        ev.preventDefault();
        var res = form.parentNode.querySelector('[data-atn-red-res]'), pag = form.dataset.pag;
        delete form.dataset.pag;
        if (res.atnInicial == null) res.atnInicial = res.innerHTML;
        linea(res, 'dp-zd-cargando', 'fa-spinner fa-spin', form.getAttribute('data-atn-cargando') || 'Buscando prestadores en la red de su plan…');
        // Los combos de selección múltiple terminan de elegir lo pendiente antes de leer el formulario (combo-multiple.js).
        (window.ComboMultiple ? window.ComboMultiple.listo(form) : Promise.resolve()).then(function () {
        var datos = new URLSearchParams(new FormData(form));
        // La página: la pone el botón de paginar de los resultados (data-atn-pag); una búsqueda nueva empieza en la 1.
        if (pag) datos.set('pag', pag);
        fetch(form.getAttribute('data-atn-red') + '&' + datos.toString(), { credentials: 'same-origin', headers: CABECERAS })
            .then(function (r) {
                if (r.redirected) throw 'sesion';
                if (r.status !== 200) throw 'fallo';
                return r.text();
            })
            .then(function (html) { res.innerHTML = html; })   // vista Razor de Nexus, escapada en el servidor
            .catch(function (e) {
                linea(res, 'dp-zd-fallo', 'fa-exclamation-triangle', e === 'sesion' ? 'Tu sesión venció: recarga la página.' : 'La búsqueda no respondió.',
                      e === 'sesion' ? null : function () { form.requestSubmit ? form.requestSubmit() : form.submit(); });
            });
        });
    });

    // Paginar los resultados de un buscador: el botón dice la página y se vuelve a mandar su formulario, con los mismos filtros.
    document.addEventListener('click', function (ev) {
        var b = ev.target.closest ? ev.target.closest('[data-atn-pag]') : null;
        if (!b) return;
        var res = b.closest('[data-atn-red-res]'), form = res && res.parentNode.querySelector('form[data-atn-red]');
        if (!form) return;
        ev.preventDefault();
        form.dataset.pag = b.getAttribute('data-atn-pag');
        form.requestSubmit ? form.requestSubmit() : form.dispatchEvent(new Event('submit', { cancelable: true, bubbles: true }));
        form.scrollIntoView({ block: 'nearest' });
    });
    // Una sugerencia de los resultados («Sumar Guayaquil», «Ver los genéricos»): pone el valor en su combo del formulario y vuelve a buscar.
    document.addEventListener('click', function (ev) {
        var b = ev.target.closest ? ev.target.closest('[data-atn-sumar]') : null;
        if (!b || !window.ComboMultiple) return;
        // data-hist-abrir = el buscador de OTRO cajón («Va con 12 diagnósticos» del vademécum lleva a Correlaciones): ese cajón lo
        // abre aud-historial.js con el mismo clic, y aquí se llena su formulario. Sin él, el del propio cajón.
        var otro = b.getAttribute('data-hist-abrir'), res = otro ? null : b.closest('[data-atn-red-res]');
        var form = otro ? document.querySelector('#' + otro + ' form[data-atn-red]') : res && res.parentNode.querySelector('form[data-atn-red]');
        if (!form) return;
        if (!otro) ev.preventDefault();
        // data-atn-vaciar: la sugerencia es una búsqueda nueva (no se suma a lo que había): primero se limpia el formulario.
        if (b.hasAttribute('data-atn-vaciar')) form.reset();
        var op = { v: b.getAttribute('data-v'), n: b.getAttribute('data-n'), d: b.getAttribute('data-d') || null };
        if (!window.ComboMultiple.sumar(form, b.getAttribute('data-atn-sumar'), op)) return;
        // Y si trae un ajuste de otro campo (data-atn-campo="tipo=GENERICO"), se marca también.
        (b.getAttribute('data-atn-campo') || '').split(';').forEach(function (par) {
            var k = par.split('='); if (k.length !== 2) return;
            var r = form.querySelector('[name="' + k[0] + '"][value="' + k[1] + '"]');
            if (r) r.checked = true;
        });
        form.requestSubmit ? form.requestSubmit() : form.dispatchEvent(new Event('submit', { cancelable: true, bubbles: true }));
    });
    // «Limpiar» de un buscador: vacía también la respuesta.
    document.addEventListener('reset', function (ev) {
        var form = ev.target.closest ? ev.target.closest('form[data-atn-red]') : null;
        var res = form && form.parentNode.querySelector('[data-atn-red-res]');
        if (res && res.atnInicial != null) res.innerHTML = res.atnInicial;   // el aviso que trajo la vista, guardado al buscar
    });

    // ── «Por qué puede estar llamando»: cada cajón trae sus señales ([data-atn=alertas] > p[data-tono]) y aquí se juntan en la
    //    ficha, de la más grave a la más leve, cada una con el enlace a su cajón. Cuando ya llegaron todos, se dice si no hay nada.
    var porque = document.querySelector('[data-atn-porque]'), pedidos = 0, llegados = 0;
    var PESO = { bad: 0, warn: 1, info: 2 };
    function senales(marca, origen) {
        if (!porque) return;
        var lista = porque.querySelector('[data-atn-porque-lista]'), id = marca.getAttribute('data-id');
        [].slice.call(lista.querySelectorAll('[data-de="' + id + '"]')).forEach(function (x) { x.remove(); });
        // Las tarjetas vienen armadas del servidor (vista _Alertas, escapada en Razor): se pasan tal cual y abren su cajón.
        if (origen) [].slice.call(origen.querySelectorAll('article')).forEach(function (art) {
            var tono = PESO.hasOwnProperty(art.getAttribute('data-tono')) ? art.getAttribute('data-tono') : 'info';
            art.setAttribute('data-de', id);
            art.setAttribute('data-clave', PESO[tono] + '|' + (art.getAttribute('data-cuando') || ''));
            art.setAttribute('data-hist-abrir', id);
            art.setAttribute('aria-controls', id);
            art.setAttribute('title', 'Ver el detalle en «' + (marca.getAttribute('data-titulo') || 'su cajón') + '»');
            lista.appendChild(document.importNode(art, true));
        });
        // De lo más grave a lo más leve; dentro de cada tono, lo más reciente primero.
        [].slice.call(lista.children).sort(function (x, y) {
            var a = x.getAttribute('data-clave').split('|'), c = y.getAttribute('data-clave').split('|');
            return a[0] !== c[0] ? a[0] - c[0] : (a[1] < c[1] ? 1 : a[1] > c[1] ? -1 : 0);
        }).forEach(function (x) { lista.appendChild(x); });
        pintarPorque();
    }
    function pintarPorque() {
        if (!porque) return;
        var hay = porque.querySelector('[data-atn-porque-lista]').children.length > 0, falta = llegados < pedidos;
        porque.querySelector('[data-atn-porque-espera]').hidden = !falta;
        porque.querySelector('[data-atn-porque-vacio]').hidden = hay || falta;
        var prog = document.querySelector('[data-atx-progreso]');
        if (prog) prog.textContent = falta ? 'consultando ' + (pedidos - llegados) + ' de ' + pedidos + ' en paralelo; cada uno aparece al llegar' : '';
    }

    document.addEventListener('keydown', function (ev) {
        var t = ev.target;
        if ((ev.key === 'Enter' || ev.key === ' ') && t.classList && t.classList.contains('fx-ab') && t.hasAttribute('data-hist-abrir')) { ev.preventDefault(); t.click(); }
    });

    // ── Pedir un cajón ──────────────────────────────────────────────────────────────────────────────────
    function cargar(marca, forzar, boton) {
        var lugar = document.querySelector(marca.getAttribute('data-slot')), id = marca.getAttribute('data-id');
        if (!lugar) return;
        if (boton) {
            boton.setAttribute('aria-busy', 'true');
            var gira = boton.querySelector('.fa');
            if (gira) gira.classList.add('fa-spin');
        } else { estado(lugar, marca, 'cargando'); pedidos++; }
        var primera = !boton;
        var ctl = window.AbortController ? new AbortController() : null;
        var reloj = ctl ? setTimeout(function () { ctl.abort(); }, 50000) : null;
        fetch(marca.getAttribute('data-url') + (forzar ? '&forzar=true' : ''), { credentials: 'same-origin', signal: ctl ? ctl.signal : undefined, headers: CABECERAS })
            .then(function (r) {
                if (r.redirected) throw 'sesion';
                if (r.status === 204) return null;
                if (r.status !== 200) throw 'fallo';
                return r.text();
            })
            .then(function (html) {
                var viejo = document.getElementById(id);
                if (html == null) {
                    if (viejo) viejo.remove();
                    pestana(marca, null);
                    estado(lugar, marca, 'apagado');
                    return;
                }
                // El HTML viene de Nexus (vista Razor, con todo escapado en el servidor).
                var t = document.createElement('template');
                t.innerHTML = html;
                var chip = t.content.querySelector('[data-atn="chip"]'), nuevo = t.content.querySelector('[data-atn="panel"] > .hp');
                lugar.innerHTML = chip ? chip.innerHTML : '';
                senales(marca, t.content.querySelector('[data-atn="alertas"]'));
                insignias(marca, t.content.querySelector('[data-atn="insignias"]'));
                if (!nuevo) { if (viejo) viejo.remove(); pestana(marca, null); return; }
                if (viejo) {
                    if (viejo.classList.contains('is-abierto')) { nuevo.hidden = false; nuevo.classList.add('is-abierto'); nuevo.dataset.listo = '1'; }
                    if (viejo.classList.contains('is-ancho')) nuevo.classList.add('is-ancho');
                    viejo.replaceWith(nuevo);
                } else document.body.appendChild(nuevo);
                vigilar(nuevo);
                if (!nuevo.hidden) alVerse(nuevo);
                pestana(marca, nuevo);
            })
            .catch(function (e) {
                if (!boton) estado(lugar, marca, e === 'sesion' ? 'sesion' : 'fallo', function () { cargar(marca, true); });
            })
            .then(function () {
                if (primera) { llegados++; pintarPorque(); }
                if (reloj) clearTimeout(reloj);
                if (boton) {
                    boton.removeAttribute('aria-busy');
                    var gira = boton.querySelector('.fa');
                    if (gira) gira.classList.remove('fa-spin');
                }
            });
    }

    document.addEventListener('DOMContentLoaded', function () {
        document.querySelectorAll('[data-atn-cajon]').forEach(function (m) { cargar(m, false); });
    });

    // ── Las insignias que trae un cajón para el riel ([data-atn="insignias"]: «varias quejas»…): van junto al estado del contrato,
    //    y al volver a consultar ese cajón se reemplazan las suyas.
    function insignias(marca, origen) {
        var riel = document.querySelector('.fx-chips.aud-ficha-estado'), id = marca.getAttribute('data-id');
        if (!riel) return;
        [].slice.call(riel.querySelectorAll('[data-de="' + id + '"]')).forEach(function (x) { x.remove(); });
        if (origen) [].slice.call(origen.children).forEach(function (el) {
            var c = document.importNode(el, true);
            c.setAttribute('data-de', id);
            riel.appendChild(c);
        });
    }
    window.AtnInsignias = insignias;

    // ── Lo que se trae al abrirlo (details[data-atn-bajo]): los movimientos de una autorización, las sesiones de una terapia, los
    //    diagnósticos de una medicina. Una vez; si falla, «Reintentar». Es HTML de una vista Razor de Nexus, escapado en el servidor.
    function bajar(det, forzar) {
        var cuerpo = det.querySelector('[data-atn-bajo-cuerpo]') || det;
        det.setAttribute('data-estado', 'cargando');
        linea(cuerpo, 'dp-zd-cargando', 'fa-spinner fa-spin', det.getAttribute('data-atn-cargando') || 'Consultando…');
        fetch(det.getAttribute('data-atn-bajo') + (forzar ? '&forzar=true' : ''), { credentials: 'same-origin', headers: CABECERAS })
            .then(function (r) {
                if (r.redirected) throw 'sesion';
                if (r.status === 204) return '';
                if (r.status !== 200) throw 'fallo';
                return r.text();
            })
            .then(function (html) {
                det.setAttribute('data-estado', 'listo');
                if (html) cuerpo.innerHTML = html;
                else linea(cuerpo, 'dp-zd-vacio', 'fa-info-circle', det.getAttribute('data-atn-vacio') || 'No hay nada que mostrar.');
            })
            .catch(function (e) {
                det.setAttribute('data-estado', 'fallo');
                linea(cuerpo, 'dp-zd-fallo', 'fa-exclamation-triangle', e === 'sesion' ? 'Tu sesión venció: recarga la página.' : 'La fuente no respondió.',
                      e === 'sesion' ? null : function () { bajar(det, true); });
            });
    }
    document.addEventListener('toggle', function (ev) {
        var d = ev.target;
        if (d.matches && d.matches('details[data-atn-bajo]') && d.open && !d.getAttribute('data-estado')) bajar(d, false);
    }, true);

    // «Ver completo» de los textos de Zendesk (notas, respuestas, quejas): en Auditoría lo registran aud-quejas.js y
    // aud-docprevios.js, que esta pantalla no carga. Sin esto, el botón no hacía nada.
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
})();
