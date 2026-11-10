// Carta al cliente (panel #audCarta). Abrir y cerrar lo hace aud-historial.js (data-hist-abrir / data-hist-cerrar); aquí:
//   · «Redactar carta» manda el tipo, la firma, la nota, lo que comunica la carta si el dictamen escala el caso (lo marca el
//     auditor: pedir documentos, negar, una parte pagada; pueden ir juntas) y,
//     si ya hay una carta, la versión anterior con las respuestas del auditor a las preguntas (RedactarCarta), y muestra la
//     versión que vuelve;
//   · la versión se pinta con lo que se corrigió, lo que pregunta, lo que Nexus revisó y la carta, con cada cita marcada:
//     verde si está en los documentos del sobre (un clic la abre en Soportes), ámbar si no;
//   · «Copiar carta» la copia en texto simple y avisa al servidor qué versión se usó (CartaCopiada).
// Todo el texto del modelo entra como texto (textContent), nunca como HTML.
(function () {
    var hp = document.getElementById('audCarta');
    if (!hp) return;
    var versiones = [];
    try { versiones = JSON.parse((document.getElementById('audCartaVersiones') || {}).textContent || '[]') || []; } catch (e) { versiones = []; }
    versiones.sort(function (a, b) { return a.numero - b.numero; });
    var sinGuardar = null;          // la última versión, si la base no dejó guardarla
    var mostrada = null;            // la versión en pantalla
    var respuestas = {};            // pregunta → respuesta, de la versión en pantalla
    var redactando = false;
    var dictamen = hp.getAttribute('data-dictamen');
    var docBase = hp.getAttribute('data-doc-base') || '';

    function q(sel) { return hp.querySelector(sel); }
    function el(tag, clase, texto) {
        var x = document.createElement(tag);
        if (clase) x.className = clase;
        if (texto != null) x.textContent = texto;
        return x;
    }
    function ico(nombre) { var i = el('i', 'fa ' + nombre); i.setAttribute('aria-hidden', 'true'); return i; }
    function hora(iso) {
        var d = new Date(iso);
        if (isNaN(d)) return '';
        return d.toLocaleString('es-EC', { timeZone: 'America/Guayaquil', day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' });
    }
    function token() { var t = document.querySelector('input[name=__RequestVerificationToken]'); return t ? t.value : ''; }
    function todas() { return sinGuardar ? versiones.concat([sinGuardar]) : versiones; }

    function vista(nombre) {
        hp.querySelectorAll('[data-carta-vista]').forEach(function (s) { s.hidden = s.getAttribute('data-carta-vista') !== nombre; });
        var pasos = hp.querySelectorAll('[data-ct-paso]');
        pasos.forEach(function (p) {
            var n = p.getAttribute('data-ct-paso');
            p.classList.toggle('is-on', nombre === 'datos' ? n === '1' : nombre === 'resultado' ? n !== '1' : false);
            p.classList.toggle('is-hecho', nombre !== 'datos' && n === '1');
        });
        var cuerpo = q('.hp-cuerpo'); if (cuerpo) cuerpo.scrollTop = 0;
    }

    function error(texto) { var e = q('[data-carta-error]'); if (e) e.textContent = texto || ''; }

    // ── Redactar ──────────────────────────────────────────────────────────────
    var reloj = null;
    function redactar(sobre) {
        if (redactando) return;
        var nombre = (q('#ctFirmaNombre') || {}).value || '';
        if (!nombre.trim()) { vista('datos'); error('Escribe el nombre de quien firma la carta.'); q('#ctFirmaNombre').focus(); return; }
        // Caso escalado: el auditor marca qué comunica la carta, con lo más probable ya marcado (el servidor vuelve a comprobarlo).
        var caja = q('#ctComunica'), marcas = comunica();
        if (caja) {
            var falta = marcas.indexOf('N') < 0 && marcas.indexOf('D') < 0
                ? (marcas.length ? 'Si solo se pagó, no hay carta que redactar: lo comunica la liquidación. Marca también lo que se niega o los documentos que faltan.'
                                 : 'Marca qué comunica la carta: el dictamen escala el caso y no lo decide.')
                : (marcas.indexOf('N') >= 0 && caja.getAttribute('data-dictamen-niega') !== '1' && !((q('#ctNota') || {}).value || '').trim()
                    ? 'El dictamen no niega nada: escribe en «Nota para la carta» qué se niega y por qué.' : '');
            if (falta) { vista('datos'); error(falta); faltaMarcar(falta); (falta.indexOf('Nota') > 0 ? q('#ctNota') : caja.querySelector('input')).focus(); return; }
        }
        error('');
        var tipo = (hp.querySelector('input[name=ctTipo]:checked') || {}).value || 'primera';
        var lista = [];
        if (sobre && sobre.preguntas) sobre.preguntas.forEach(function (p) {
            var r = respuestas[p.pregunta];
            if (r && r.trim()) lista.push({ pregunta: p.pregunta, respuesta: r.trim() });
        });
        var cuerpo = {
            caseCode: hp.getAttribute('data-case'), tipo: tipo,
            comunica: caja ? marcas.join(',') : null,
            firmaNombre: nombre.trim(), firmaArea: ((q('#ctFirmaArea') || {}).value || '').trim(),
            nota: ((q('#ctNota') || {}).value || '').trim(),
            respuestas: lista,
            anterior: sobre ? sobre.numero : null,
            cartaAnterior: sobre ? sobre.carta : null    // por si esa versión no quedó guardada
        };
        redactando = true;
        var desde = Date.now();
        var r = q('[data-carta-reloj]');
        vista('redactando');
        if (r) r.textContent = '';
        reloj = setInterval(function () {
            var s = Math.round((Date.now() - desde) / 1000);
            if (r) r.textContent = s < 60 ? s + ' s' : Math.floor(s / 60) + ' min ' + (s % 60) + ' s';
        }, 1000);
        fetch(hp.getAttribute('data-carta-url'), {
            method: 'POST', credentials: 'same-origin',
            headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token(), 'X-Requested-With': 'XMLHttpRequest' },
            body: JSON.stringify(cuerpo)
        }).then(function (res) {
            if (res.redirected || res.status === 401) throw 'Tu sesión venció: recarga la página.';
            if (res.status === 403) return res.text().then(function (t) { throw t || 'Este caso no es tuyo.'; });
            if (!res.ok) throw 'No se pudo redactar la carta en este momento. Intenta de nuevo.';
            return res.json();
        }).then(function (j) {
            if (!j || !j.ok) throw (j && j.error) || 'No se pudo redactar la carta.';
            var v = j.version;
            if (j.guardada) { versiones.push(v); sinGuardar = null; }
            else { v.guardada = false; sinGuardar = v; }
            respuestas = {};
            mostrar(v);
            tarjeta(v);
        }).catch(function (e) {
            vista(mostrada ? 'resultado' : 'datos');
            if (mostrada) mostrar(mostrada, typeof e === 'string' ? e : 'No se pudo redactar la carta. Intenta de nuevo.');
            else error(typeof e === 'string' ? e : 'No se pudo redactar la carta. Intenta de nuevo.');
        }).finally(function () {
            redactando = false;
            clearInterval(reloj);
        });
    }

    // La línea «Última carta» de la tarjeta, al día con la versión nueva.
    function tarjeta(v) {
        var t = document.querySelector('.ct-tarjeta');
        if (!t) return;
        var b = t.querySelector('[data-carta-ir]');
        if (b) {
            b.setAttribute('data-carta-ir', 'resultado');
            var etiqueta = b.querySelector('[data-carta-etiqueta]'); if (etiqueta) etiqueta.textContent = 'Ver la carta';
            b.querySelector('.fa').className = 'fa fa-envelope-open-o';
        }
        var u = t.querySelector('.ct-tarjeta-ultima');
        if (!u) { u = el('p', 'ct-tarjeta-ultima'); t.querySelector('.ct-tarjeta-txt').appendChild(u); }
        u.textContent = '';
        u.appendChild(ico('fa-history'));
        u.appendChild(document.createTextNode(' Última carta: ' + hora(v.fecha) + ', por ' + (v.nombre || v.usuario || '') + (v.guardada === false ? ' · sin guardar en el caso' : '')));
    }

    // ── Pintar una versión ────────────────────────────────────────────────────
    function mostrar(v, aviso) {
        mostrada = v;
        var res = q('[data-carta-vista="resultado"]');
        res.textContent = '';
        var lista = todas(), i = lista.indexOf(v);

        // Barra: versión y acciones
        var barra = el('div', 'ct-barra');
        var ver = el('span', 'ct-version');
        if (lista.length > 1) {
            var ant = el('button', 'ct-nav'); ant.type = 'button'; ant.title = 'Versión anterior'; ant.setAttribute('aria-label', 'Versión anterior'); ant.appendChild(ico('fa-chevron-left'));
            ant.disabled = i <= 0; ant.addEventListener('click', function () { respuestas = {}; mostrar(lista[i - 1]); });
            ver.appendChild(ant);
        }
        var txt = el('span');
        txt.appendChild(document.createTextNode('Versión '));
        txt.appendChild(el('b', null, String(v.numero)));
        txt.appendChild(document.createTextNode((lista.length > 1 ? ' de ' + lista.length : '') + ' · ' + hora(v.fecha) + (v.nombre ? ' · ' + v.nombre : '')));
        ver.appendChild(txt);
        if (lista.length > 1) {
            var sig = el('button', 'ct-nav'); sig.type = 'button'; sig.title = 'Versión siguiente'; sig.setAttribute('aria-label', 'Versión siguiente'); sig.appendChild(ico('fa-chevron-right'));
            sig.disabled = i >= lista.length - 1; sig.addEventListener('click', function () { respuestas = {}; mostrar(lista[i + 1]); });
            ver.appendChild(sig);
        }
        barra.appendChild(ver);
        var acc = el('div', 'ct-acciones');
        var datos = el('button', 'ct-btn ct-btn-sec ct-btn-sm'); datos.type = 'button'; datos.appendChild(ico('fa-sliders')); datos.appendChild(document.createTextNode(' Cambiar los datos'));
        datos.addEventListener('click', function () { error(''); vista('datos'); });
        var otra = el('button', 'ct-btn ct-btn-sec ct-btn-sm'); otra.type = 'button'; otra.appendChild(ico('fa-refresh')); otra.appendChild(document.createTextNode(' Volver a redactar'));
        otra.title = 'Redacta otra versión sobre esta, con tus respuestas';
        otra.addEventListener('click', function () { redactar(v); });
        var copiar = el('button', 'ct-btn ct-btn-pri ct-btn-sm'); copiar.type = 'button'; copiar.appendChild(ico('fa-clipboard')); copiar.appendChild(document.createTextNode(' Copiar carta'));
        copiar.addEventListener('click', function () { copiarCarta(v, copiar); });
        acc.appendChild(datos); acc.appendChild(otra); acc.appendChild(copiar);
        barra.appendChild(acc);
        res.appendChild(barra);

        if (aviso) res.appendChild(senal('is-bad', 'fa-exclamation-circle', aviso));
        if (v.guardada === false) {
            var aviso1 = senal('is-warn', 'fa-exclamation-triangle', 'No se pudo guardar esta carta en el caso: si cierras la página antes de guardarla, se pierde.');
            var guardar = el('button', 'ct-btn ct-btn-sec ct-btn-sm'); guardar.type = 'button';
            guardar.appendChild(ico('fa-floppy-o')); guardar.appendChild(document.createTextNode(' Volver a guardar'));
            guardar.addEventListener('click', function () { volverAGuardar(v, guardar); });
            aviso1.querySelector('p').appendChild(document.createElement('br'));
            aviso1.querySelector('p').appendChild(guardar);
            res.appendChild(aviso1);
        }
        if (String(v.dictamenTicks) !== String(dictamen)) res.appendChild(senal('is-warn', 'fa-exclamation-triangle', 'Esta carta se redactó con un dictamen anterior. Vuelve a redactarla con el dictamen actual.'));

        // Lo que se corrigió
        if (v.correcciones && v.correcciones.length) {
            var b1 = bloque('fa-pencil-square-o', 'Lo que se corrigió', 'revísalo antes de copiar');
            var ul = el('ul', 'ct-cambios');
            v.correcciones.forEach(function (c) {
                var li = el('li');
                li.appendChild(el('del', null, c.antes || '—'));
                li.appendChild(ico('fa-long-arrow-right'));
                li.appendChild(el('ins', null, c.despues || '—'));
                if (c.porque) li.appendChild(el('small', null, c.porque));
                ul.appendChild(li);
            });
            b1.appendChild(ul);
            res.appendChild(b1);
        }

        // Lo que pregunta
        if (v.preguntas && v.preguntas.length) {
            var b2 = bloque('fa-question-circle', 'Antes de usarla, confirma', 'la carta no lo resuelve por su cuenta');
            v.preguntas.forEach(function (p) { b2.appendChild(pregunta(p)); });
            // El botón va aquí, junto a lo que se responde: el de arriba queda fuera de la vista al bajar a las preguntas.
            var nota = el('div', 'ct-respondidas');
            nota.appendChild(el('span', null, 'Con tus respuestas, Nexus ajusta la carta sobre esta versión.'));
            var rehacer = el('button', 'ct-btn ct-btn-sec ct-btn-sm'); rehacer.type = 'button';
            rehacer.appendChild(ico('fa-refresh')); rehacer.appendChild(document.createTextNode(' Volver a redactar con mis respuestas'));
            rehacer.addEventListener('click', function () { redactar(v); });
            nota.appendChild(rehacer);
            b2.appendChild(nota);
            res.appendChild(b2);
        }
        if (v.respuestas && v.respuestas.length) {
            var b3 = bloque('fa-check-square-o', 'Con estas respuestas', null);
            var ul3 = el('ul', 'ct-revisado');
            v.respuestas.forEach(function (r) { ul3.appendChild(item('is-info', 'fa-angle-right', r.pregunta + ' → ' + r.respuesta)); });
            b3.appendChild(ul3);
            res.appendChild(b3);
        }

        // Lo que Nexus revisó en la carta
        var citas = v.citas || [], bien = citas.filter(function (c) { return c.encontrada; }), mal = citas.filter(function (c) { return !c.encontrada; });
        var b4 = bloque('fa-search', 'Nexus revisó la carta', null);
        var ul4 = el('ul', 'ct-revisado');
        if (bien.length) ul4.appendChild(item('is-ok', 'fa-check', bien.length === 1 ? 'La cita está literal en los documentos (marcada en verde: un clic la abre en Soportes).'
                                                                               : 'Las ' + bien.length + ' citas están literales en los documentos (marcadas en verde: un clic abre cada una en Soportes).'));
        mal.forEach(function (c) { ul4.appendChild(item('is-warn', 'fa-exclamation-triangle', 'No está literal en los documentos: «' + c.texto + '». Corrígela o quita las comillas.')); });
        if (!citas.length) ul4.appendChild(item('is-info', 'fa-info-circle', 'La carta no tiene citas entre comillas.'));
        (v.reglas || []).forEach(function (r) { ul4.appendChild(item('is-warn', 'fa-exclamation-triangle', r)); });
        if (!(v.reglas || []).length) ul4.appendChild(item('is-ok', 'fa-check', 'Saludo, fechas en letras, sin códigos ni montos, y los canales de atención.'));
        (v.avisos || []).forEach(function (a) { ul4.appendChild(item('is-info', 'fa-info-circle', a)); });
        b4.appendChild(ul4);
        res.appendChild(b4);

        // La carta
        res.appendChild(papel(v));
        var pie = el('div', 'ct-papel-pie');
        var p1 = el('span'); p1.appendChild(ico('fa-info-circle')); p1.appendChild(document.createTextNode('Nexus no envía la carta: cópiala y pégala en el ticket de Zendesk.'));
        pie.appendChild(p1);
        var p2 = el('span', v.guardada === false ? 'is-warn' : 'is-ok');
        p2.setAttribute('data-carta-estado', '');
        estado(p2, v);
        pie.appendChild(p2);
        res.appendChild(pie);
        vista('resultado');
    }

    function estado(lugar, v) {
        lugar.textContent = '';
        if (v.guardada === false) { lugar.appendChild(ico('fa-exclamation-triangle')); lugar.appendChild(document.createTextNode('Sin guardar en el caso')); return; }
        lugar.appendChild(ico('fa-check-circle'));
        lugar.appendChild(document.createTextNode('Guardada en el caso' + (v.copiada ? ' · copiada el ' + hora(v.copiada) : '')));
    }

    function senal(tono, icono, texto) {
        var s = el('div', 'hp-senal ' + tono);
        s.appendChild(ico(icono));
        s.appendChild(el('p', null, texto));
        return s;
    }
    function bloque(icono, titulo, sub) {
        var b = el('div', 'ct-bloque');
        var h = el('h4');
        h.appendChild(ico(icono));
        h.appendChild(document.createTextNode(' ' + titulo));
        if (sub) h.appendChild(el('small', null, sub));
        b.appendChild(h);
        return b;
    }
    function item(tono, icono, texto) {
        var li = el('li', tono);
        li.appendChild(ico(icono));
        li.appendChild(el('span', null, texto));
        return li;
    }

    function pregunta(p) {
        var caja = el('div', 'ct-pregunta');
        caja.appendChild(ico('fa-exclamation-triangle'));
        var cuerpo = el('div');
        cuerpo.appendChild(el('b', null, p.pregunta));
        if (p.porque) cuerpo.appendChild(el('span', 'ct-pregunta-porque', p.porque));
        var fila = el('div', 'ct-resp');
        var chips = [];
        var libre = el('input', 'ct-otra');
        libre.type = 'text'; libre.maxLength = 600; libre.placeholder = 'Otra respuesta';
        libre.setAttribute('aria-label', 'Otra respuesta a: ' + p.pregunta);
        (p.opciones || []).forEach(function (o) {
            var c = el('button', 'ct-chip', o);
            c.type = 'button';
            c.setAttribute('aria-pressed', respuestas[p.pregunta] === o ? 'true' : 'false');
            c.addEventListener('click', function () {
                var si = c.getAttribute('aria-pressed') !== 'true';
                chips.forEach(function (x) { x.setAttribute('aria-pressed', 'false'); });
                c.setAttribute('aria-pressed', si ? 'true' : 'false');
                respuestas[p.pregunta] = si ? o : '';
                if (si) libre.value = '';
            });
            chips.push(c);
            fila.appendChild(c);
        });
        libre.addEventListener('input', function () {
            chips.forEach(function (x) { x.setAttribute('aria-pressed', 'false'); });
            respuestas[p.pregunta] = libre.value;
        });
        fila.appendChild(libre);
        cuerpo.appendChild(fila);
        caja.appendChild(cuerpo);
        return caja;
    }

    // La carta en párrafos, con cada cita marcada donde aparece.
    function papel(v) {
        var hoja = el('div', 'ct-papel');
        hoja.setAttribute('aria-label', 'Carta al cliente');
        var citas = (v.citas || []).filter(function (c) { return c.crudo; });
        (v.carta || '').split(/\n\s*\n/).forEach(function (parrafo) {
            var p = el('p');
            parrafo.split('\n').forEach(function (linea, n) {
                if (n > 0) p.appendChild(document.createElement('br'));
                marcar(p, linea, citas);
            });
            hoja.appendChild(p);
        });
        return hoja;
    }
    function marcar(destino, texto, citas) {
        var pos = 0;
        while (pos < texto.length) {
            var mejor = null, en = -1;
            citas.forEach(function (c) {
                var k = texto.indexOf(c.crudo, pos);
                if (k >= 0 && (en < 0 || k < en)) { en = k; mejor = c; }
            });
            if (!mejor) { destino.appendChild(document.createTextNode(texto.slice(pos))); return; }
            if (en > pos) destino.appendChild(document.createTextNode(texto.slice(pos, en)));
            destino.appendChild(cita(mejor));
            pos = en + mejor.crudo.length;
        }
    }
    function cita(c) {
        if (!c.encontrada) {
            var m = el('mark', 'ct-cita is-mal', c.crudo);
            m.title = 'No está literal en los documentos del sobre';
            return m;
        }
        // Un enlace (no un botón): se parte en renglones como el texto. Lo abre en Soportes el manejador de .js-verfuente.
        var a = el('a', 'ct-cita is-ok js-verfuente', c.crudo);
        a.href = '#';
        a.setAttribute('data-url', docBase + '&fileId=' + c.dataFileId + '&inline=true');
        a.setAttribute('data-nombre', c.archivo || '');
        a.setAttribute('data-pagina', c.pagina || 1);
        a.setAttribute('data-evid', c.evidencia || '');
        a.setAttribute('data-file-id', c.dataFileId);
        a.title = 'Está en ' + (c.archivo || 'un documento') + ', hoja ' + (c.pagina || 1) + ': un clic la abre en Soportes';
        return a;
    }

    // ── Volver a guardar (la base falló al redactarla) ──────────────────────────
    function volverAGuardar(v, boton) {
        if (boton.disabled) return;
        boton.disabled = true;
        boton.querySelector('.fa').className = 'fa fa-spinner fa-spin';
        var copia = {};
        Object.keys(v).forEach(function (k) { if (k !== 'guardada') copia[k] = v[k]; });
        fetch(hp.getAttribute('data-guardar-url'), {
            method: 'POST', credentials: 'same-origin',
            headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token(), 'X-Requested-With': 'XMLHttpRequest' },
            body: JSON.stringify({ caseCode: hp.getAttribute('data-case'), version: copia })
        }).then(function (r) {
            if (r.redirected || r.status === 401) throw 'Tu sesión venció: copia la carta y recarga la página.';
            if (!r.ok) throw 'No se pudo guardar. Copia la carta para no perderla.';
            return r.json();
        }).then(function (j) {
            if (!j || !j.ok) throw (j && j.error) || 'No se pudo guardar. Copia la carta para no perderla.';
            if (sinGuardar === v) sinGuardar = null;
            if (versiones.indexOf(j.version) < 0) versiones.push(j.version);
            mostrar(j.version);
            tarjeta(j.version);
        }).catch(function (e) {
            mostrar(v, typeof e === 'string' ? e : 'No se pudo guardar. Copia la carta para no perderla.');
        });
    }

    // ── Copiar ───────────────────────────────────────────────────────────────
    function copiarCarta(v, boton) {
        var texto = v.carta || '';
        var hecho = function () {
            var antes = boton.lastChild.textContent;
            boton.lastChild.textContent = ' Copiada';
            boton.querySelector('.fa').className = 'fa fa-check';
            setTimeout(function () { boton.lastChild.textContent = antes; boton.querySelector('.fa').className = 'fa fa-clipboard'; }, 2000);
            if (v.guardada === false) return;
            fetch(hp.getAttribute('data-copiada-url'), {
                method: 'POST', credentials: 'same-origin',
                headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token(), 'X-Requested-With': 'XMLHttpRequest' },
                body: JSON.stringify({ caseCode: hp.getAttribute('data-case'), version: v.numero })
            }).then(function (r) { return r.ok ? r.json() : null; }).then(function (j) {
                if (!j || !j.ok) return;
                v.copiada = j.copiada;
                var lugar = q('[data-carta-estado]');
                if (lugar && mostrada === v) estado(lugar, v);
            }).catch(function () { /* la carta ya se copió: el registro no es indispensable */ });
        };
        // Sin portapapeles (el navegador lo bloquea): la carta queda seleccionada y se dice cómo copiarla.
        var aMano = function () {
            var hoja = q('.ct-papel');
            if (hoja) {
                var r = document.createRange(); r.selectNodeContents(hoja);
                var s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
                hoja.scrollIntoView({ block: 'nearest' });
            }
            var antes = boton.lastChild.textContent;
            boton.lastChild.textContent = ' Seleccionada: Ctrl+C para copiarla';
            setTimeout(function () { boton.lastChild.textContent = antes; }, 4000);
        };
        var respaldo = function () {
            var ta = el('textarea'); ta.value = texto; ta.setAttribute('readonly', ''); ta.style.position = 'fixed'; ta.style.opacity = '0';
            document.body.appendChild(ta); ta.select();
            var ok = false;
            try { ok = document.execCommand('copy'); } catch (e) { ok = false; }
            ta.remove();
            if (ok) hecho(); else aMano();
        };
        if (navigator.clipboard && navigator.clipboard.writeText) navigator.clipboard.writeText(texto).then(hecho, respaldo);
        else respaldo();
    }

    // ── Entradas ─────────────────────────────────────────────────────────────
    // Lo que falta marcar se dice junto a las casillas (el aviso del pie queda fuera de la vista).
    function faltaMarcar(texto) { var f = q('[data-comunica-error]'); if (f) f.textContent = texto || ''; }
    // Caso escalado: lo que el auditor marcó que comunica la carta, en el orden «P,N,D».
    function comunica() {
        var m = [];
        ['P', 'N', 'D'].forEach(function (v) { var i = q('#ctComunica input[value="' + v + '"]'); if (i && i.checked) m.push(v); });
        return m;
    }
    // El ejemplo bajo cada tipo de comunicación sigue a lo marcado.
    function ejemplos() {
        if (!q('#ctComunica')) return;
        var cual = { 'D': 'devolucion', 'N': 'otra', 'P,N': 'parcial', 'P,D': 'parcialdoc', 'N,D': 'negdoc', 'P,N,D': 'todo' }[comunica().join(',')] || 'nada';
        hp.querySelectorAll('[data-ct-ej]').forEach(function (s) {
            try { s.textContent = JSON.parse(s.getAttribute('data-ct-ej'))[cual] || ''; } catch (e) { /* se queda el texto del servidor */ }
        });
    }
    hp.addEventListener('change', function (e) { if (e.target.closest && e.target.closest('#ctComunica')) { ejemplos(); error(''); faltaMarcar(''); } });
    ejemplos();
    hp.addEventListener('click', function (e) {
        if (e.target.closest('[data-carta-redactar]')) redactar(mostrada || versiones[versiones.length - 1] || null);
    });
    // La tarjeta abre el panel (aud-historial.js) en la vista que le toca: la última carta, o los datos si no hay.
    document.addEventListener('click', function (e) {
        var b = e.target.closest ? e.target.closest('[data-carta-ir]') : null;
        if (!b || redactando) return;
        var ultima = sinGuardar || versiones[versiones.length - 1];
        if (b.getAttribute('data-carta-ir') === 'resultado' && ultima) { if (mostrada !== ultima) mostrar(ultima); else vista('resultado'); }
        else vista('datos');
    });
    vista(versiones.length ? 'resultado' : 'datos');
    if (versiones.length) mostrar(versiones[versiones.length - 1]);
})();
