// Los contratos del paciente: todos en los que está o estuvo (titular o dependiente). Se piden POR PARTES, cada una cuando hace
// falta y una sola vez:
//   1. al abrir el caso, en segundo plano ([data-recorrido-url] + parte=resumen, consulta liviana): el chip «Contratos del
//      paciente: 2 activos · 1 anulado» junto a «Contrato vigente», la pestaña lateral con CUÁNTOS son y el cajón vacío;
//   2. al abrir el cajón (el chip o la pestaña): lo de adentro, la vista Cobertura y el Historial;
//   3. al desplegar un plan: sus preexistencias y quiénes están.
// El cajón es el mismo .hp de Liquidaciones: lo abren y cierran aud-historial.js. Si algo falla, se dice y se puede reintentar.
(function () {
    var ID = 'audContratos';
    var CABECERAS = { credentials: 'same-origin', headers: { 'X-Requested-With': 'XMLHttpRequest' } };

    function pedir(url) {
        return fetch(url, CABECERAS).then(function (r) {
            if (r.redirected) throw 'sesion';
            if (r.status === 204) return '';
            if (r.status !== 200) throw 'fallo';
            return r.text();
        });
    }

    // Un aviso de error con «Reintentar» (o, si la sesión venció, que recargue).
    function fallo(lugar, e, texto, reintentar) {
        lugar.innerHTML = '';
        var p = document.createElement('p'); p.className = 'rc-cargando is-mal'; p.setAttribute('role', 'status');
        p.textContent = e === 'sesion' ? 'Tu sesión venció: recarga la página.' : texto + ' ';
        if (e !== 'sesion') {
            var b = document.createElement('button'); b.type = 'button'; b.className = 'rc-reintentar'; b.textContent = 'Reintentar';
            b.addEventListener('click', function (ev) { ev.stopPropagation(); reintentar(); });
            p.appendChild(b);
        }
        lugar.appendChild(p);
    }

    // ── 2. Lo de adentro del cajón, al abrirlo ──
    function cargarCuerpo(hp, forzar) {
        var cuerpo = hp.querySelector('.hp-cuerpo');
        if (!cuerpo || hp.getAttribute('aria-busy') === 'true' || (!forzar && hp.getAttribute('data-rc-estado') === 'lista')) return;
        hp.setAttribute('aria-busy', 'true');
        if (!forzar || !cuerpo.querySelector('.rc-persona'))
            cuerpo.innerHTML = '<p class="rc-cargando" role="status"><i class="fa fa-spinner fa-spin" aria-hidden="true"></i> Leyendo en Armonix los planes del paciente…</p>';
        pedir(hp.getAttribute('data-rc-cuerpo-url')).then(function (html) {
            cuerpo.innerHTML = html || '<p class="rc-cargando">Armonix no devolvió contratos para el paciente.</p>';
            hp.setAttribute('data-rc-estado', 'lista');
        }).catch(function (e) {
            fallo(cuerpo, e, 'No se pudieron leer los contratos en Armonix.', function () { cargarCuerpo(hp, true); });
        }).finally(function () { hp.removeAttribute('aria-busy'); });
    }

    // ── 3. Lo de un plan, al desplegarlo ──
    function cargarFicha(lugar) {
        if (!lugar || lugar.getAttribute('data-estado') === 'lista' || lugar.getAttribute('aria-busy') === 'true') return;
        lugar.setAttribute('aria-busy', 'true');
        lugar.innerHTML = '<p class="rc-cargando" role="status"><i class="fa fa-spinner fa-spin" aria-hidden="true"></i> Leyendo en Armonix las preexistencias y quiénes están…</p>';
        pedir(lugar.getAttribute('data-rc-ficha-url')).then(function (html) {
            lugar.innerHTML = html || '<p class="rc-cargando">Armonix no devolvió los datos de este contrato para el paciente.</p>';
            lugar.setAttribute('data-estado', 'lista');
        }).catch(function (e) {
            fallo(lugar, e, 'No se pudieron leer en Armonix.', function () { cargarFicha(lugar); });
        }).finally(function () { lugar.removeAttribute('aria-busy'); });
    }

    // El plan entero (o la línea de lo que tuvo antes) despliega y repliega su detalle.
    function alternar(card) {
        var det = card && document.getElementById(card.getAttribute('aria-controls'));
        if (!det) return;
        var abrir = det.hidden;
        det.hidden = !abrir;
        card.setAttribute('aria-expanded', abrir ? 'true' : 'false');
        card.classList.toggle('is-abierta', abrir);
        var txt = card.querySelector('[data-rc-abre-txt]');
        if (txt) txt.textContent = (abrir ? 'Ocultar' : 'Ver') + ' preexistencias y quiénes están';
        if (abrir) cargarFicha(det.querySelector('[data-rc-ficha-url]'));
    }

    // «Cobertura» o «Historial»: la misma información, dos maneras de leerla.
    function vista(hp, cual) {
        hp.querySelectorAll('[data-rc-vista]').forEach(function (b) {
            var si = b.getAttribute('data-rc-vista') === cual;
            b.classList.toggle('is-on', si); b.setAttribute('aria-pressed', si ? 'true' : 'false');
        });
        var cob = hp.querySelector('.rc-cob'), hist = hp.querySelector('.rc-hist');
        if (cob) cob.hidden = cual !== 'cobertura';
        if (hist) hist.hidden = cual !== 'historial';
    }

    document.addEventListener('click', function (e) {
        if (!e.target.closest) return;
        // El chip o la pestaña abren el cajón (aud-historial.js); aquí solo se pide lo de adentro, la primera vez.
        if (e.target.closest('[data-hist-abrir="' + ID + '"]')) { var p = document.getElementById(ID); if (p) cargarCuerpo(p); return; }
        var hp = e.target.closest('#' + ID);
        if (!hp) return;
        var b;
        if ((b = e.target.closest('[data-rc-vista]'))) { vista(hp, b.getAttribute('data-rc-vista')); return; }
        if (e.target.closest('[data-rc-reconsultar]')) { recargar(hp); return; }
        // Clic en el plan (no en lo que ya se desplegó, ni en un enlace o botón): despliega o repliega.
        var card = e.target.closest('[data-rc-abrir]');
        if (card && !e.target.closest('.rc-plan-det, .rc-ant-det, a, button')) alternar(card);
    });

    // Con el teclado: Enter o espacio sobre el plan.
    document.addEventListener('keydown', function (e) {
        var card = e.target.closest ? e.target.closest('#' + ID + ' [data-rc-abrir]') : null;
        if (card && e.target === card && (e.key === 'Enter' || e.key === ' ')) { e.preventDefault(); alternar(card); }
    });

    // «Volver a consultar»: el resumen (chip y número) y lo de adentro, otra vez.
    function recargar(hp) {
        var m = document.querySelector('[data-recorrido-url]');
        if (m) cargarResumen(m, true);
        cargarCuerpo(hp, true);
    }

    // ── 1. El resumen, al abrir el caso ──
    function pestanaLateral(hp) {
        var tabs = document.querySelector('.aud-tabs');
        if (!tabs || !hp) return;
        // Su propia clase: aud-historial.js reemplaza «.aud-reopen-hist» y, si la compartiera, la borraba.
        var vieja = tabs.querySelector('.aud-reopen-contratos');
        if (vieja) vieja.remove();
        var b = document.createElement('button');
        b.type = 'button'; b.className = 'aud-reopen aud-reopen-contratos is-visible';
        b.setAttribute('data-hist-abrir', ID); b.setAttribute('aria-controls', ID);
        b.setAttribute('aria-expanded', hp.classList.contains('is-abierto') ? 'true' : 'false');
        // El número es cuántos contratos de salud tiene o tuvo el paciente; al pasar el mouse, en qué estado están. En ámbar
        // solo si hay algo que revisar (dos o más planes ese día, o el del caso no lo cubría), como el chip.
        var total = parseInt(hp.getAttribute('data-rc-total') || '0', 10);
        var aviso = hp.getAttribute('data-rc-aviso') === '1';
        var detalle = total + (total === 1 ? ' contrato de salud' : ' contratos de salud') + ': ' + (hp.getAttribute('data-rc-conteo') || '');
        b.title = 'Los contratos del paciente · ' + detalle + (aviso ? ' · hay algo que revisar' : '');
        var i = document.createElement('i'); i.className = 'fa fa-files-o'; i.setAttribute('aria-hidden', 'true');
        b.appendChild(i); b.appendChild(document.createTextNode(' Contratos'));
        if (total > 0) {
            var badge = document.createElement('span');
            badge.className = 'hp-tab-badge aud-rc-badge' + (aviso ? ' is-aviso' : '');
            badge.textContent = String(total);
            badge.setAttribute('aria-label', detalle);
            b.appendChild(badge);
        }
        tabs.appendChild(b);
    }

    function estadoChip(slot, texto, reintentar) {
        if (!slot) return;
        slot.innerHTML = '';
        var s = document.createElement('span');
        s.className = 'aud-chip-muted aud-rc-estado'; s.setAttribute('role', 'status');
        var i = document.createElement('i'); i.className = 'fa ' + (reintentar ? 'fa-exclamation-triangle' : 'fa-spinner fa-spin'); i.setAttribute('aria-hidden', 'true');
        s.appendChild(i); s.appendChild(document.createTextNode(' ' + texto));
        if (reintentar) {
            var b = document.createElement('button'); b.type = 'button'; b.textContent = 'Reintentar';
            b.addEventListener('click', reintentar);
            s.appendChild(document.createTextNode(' · ')); s.appendChild(b);
        }
        slot.appendChild(s);
    }

    // El ↻ al final del chip (una sola pieza con él, como en Preexistencias): vuelve a consultar Armonix el resumen y, si el
    // cajón ya se abrió, también lo de adentro. Un <div> y no un <span>: «.aud-ficha-chips span» lo volvería otro chip.
    function conReconsultar(slot, marca) {
        if (!slot || !slot.querySelector('.aud-rc-chip')) return;
        var grupo = document.createElement('div');
        grupo.className = 'aud-rc-grupo';
        while (slot.firstChild) grupo.appendChild(slot.firstChild);
        var b = document.createElement('button');
        b.type = 'button'; b.className = 'aud-rc-reconsultar-btn';
        b.title = 'Volver a consultar los contratos en Armonix'; b.setAttribute('aria-label', 'Volver a consultar los contratos en Armonix');
        var i = document.createElement('i'); i.className = 'fa fa-refresh'; i.setAttribute('aria-hidden', 'true');
        b.appendChild(i);
        b.addEventListener('click', function () {
            var hp = document.getElementById(ID);
            if (hp && hp.getAttribute('data-rc-estado') === 'lista') cargarCuerpo(hp, true);
            cargarResumen(marca, true, b);
        });
        grupo.appendChild(b);
        slot.appendChild(grupo);
    }

    function cargarResumen(marca, reconsulta, boton) {
        var slot = document.querySelector('[data-rc-slot=chip]');
        if (boton) {
            if (boton.getAttribute('aria-busy') === 'true') return;   // ya está consultando
            boton.setAttribute('aria-busy', 'true');
            var gira = boton.querySelector('.fa'); if (gira) gira.classList.add('fa-spin');
            var viejoAviso = slot && slot.querySelector('.aud-rc-aviso'); if (viejoAviso) viejoAviso.remove();
        }
        if (!reconsulta) estadoChip(slot, 'Contratos: consultando…');
        pedir(marca.getAttribute('data-recorrido-url') + '&parte=resumen').then(function (html) {
            if (!html) { if (slot) slot.innerHTML = ''; return; }
            var t = document.createElement('template');
            t.innerHTML = html;
            var nuevo = t.content.querySelector('[data-rc="panel"] > .hp');
            var chip = t.content.querySelector('[data-rc="chip"]');
            if (slot && chip) { slot.innerHTML = chip.innerHTML; conReconsultar(slot, marca); }
            if (!nuevo) return;
            var viejo = document.getElementById(ID);
            if (viejo) {
                // Al volver a consultar, el cajón (abierto, con lo de adentro) se queda: solo cambian sus números.
                ['data-rc-total', 'data-rc-aviso', 'data-rc-conteo'].forEach(function (a) { viejo.setAttribute(a, nuevo.getAttribute(a)); });
                pestanaLateral(viejo);
                return;
            }
            document.body.appendChild(nuevo);
            pestanaLateral(nuevo);
        }).catch(function (e) {
            if (!reconsulta || !slot || !slot.querySelector('.aud-rc-chip')) {
                estadoChip(slot, e === 'sesion' ? 'Contratos: tu sesión venció' : 'Contratos: no se pudieron leer', e === 'sesion' ? null : function () { cargarResumen(marca); });
                return;
            }
            // Volver a consultar falló: el chip de antes se queda y se dice al lado, con «Reintentar».
            var a = document.createElement('span');
            a.className = 'aud-rc-aviso'; a.setAttribute('role', 'status');
            a.textContent = e === 'sesion' ? 'Tu sesión venció: recarga la página.' : 'No se pudo volver a consultar. ';
            if (e !== 'sesion') {
                var r = document.createElement('button'); r.type = 'button'; r.textContent = 'Reintentar';
                r.addEventListener('click', function () { var b2 = slot.querySelector('.aud-rc-reconsultar-btn'); cargarResumen(marca, true, b2); });
                a.appendChild(r);
            }
            slot.appendChild(a);
        }).finally(function () {
            if (boton && document.contains(boton)) { boton.removeAttribute('aria-busy'); var g = boton.querySelector('.fa'); if (g) g.classList.remove('fa-spin'); }
        });
    }

    document.addEventListener('DOMContentLoaded', function () {
        var m = document.querySelector('[data-recorrido-url]');
        // Después del historial: la base es la misma y no hace falta pedir todo a la vez.
        if (m) setTimeout(function () { cargarResumen(m); }, 600);
    });
})();
