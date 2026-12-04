// Tipo de reembolso (Studio): cajones laterales, el sobre en el cajón y el avance de una corrida en curso.
//   · [data-tr-abrir="id"] abre el cajón .hp con ese id; [data-tr-cerrar] o Escape lo cierran y el foco vuelve al botón.
//   · [data-tr-sobre="NA-…"] trae el detalle del sobre (Sobre?parcial=true) al cajón #trSobre. Ctrl/Cmd+clic abre la página.
//     El enlace #sobre=NA-… reabre el cajón (así vuelve tras recalificar o revisar).
//   · #trAvance con data-corriendo="1" consulta el avance cada 5 s y recarga al terminar.
//   · [data-tr-recargar="10"] recarga la página cada N segundos mientras haya una corrida en curso (lista de corridas).
(function () {
    var abiertoPor = null;

    function abrir(p, desde) {
        if (!p) return;
        document.querySelectorAll('.hp.is-abierto').forEach(function (o) { if (o !== p) cerrar(o, true); });
        p.hidden = false;
        requestAnimationFrame(function () { requestAnimationFrame(function () { p.classList.add('is-abierto'); }); });
        abiertoPor = desde || null;
        var x = p.querySelector('[data-tr-cerrar]');
        if (x) setTimeout(function () { try { x.focus({ preventScroll: true }); } catch (e) { x.focus(); } }, 60);
    }

    function cerrar(p, sinFoco) {
        if (!p || p.hidden) return;
        p.classList.remove('is-abierto');
        setTimeout(function () { if (!p.classList.contains('is-abierto')) p.hidden = true; }, 300);
        if (p.id === 'trSobre' && location.hash.indexOf('#sobre=') === 0) history.replaceState(null, '', location.pathname + location.search);
        if (!sinFoco && abiertoPor && document.contains(abiertoPor)) { try { abiertoPor.focus(); } catch (e) { /* nada */ } }
        abiertoPor = null;
    }

    function sobre(numero, desde) {
        var p = document.getElementById('trSobre');
        var cuerpo = document.getElementById('trSobreCuerpo');
        if (!p || !cuerpo) return false;
        var volver = location.pathname + location.search;
        var url = (p.getAttribute('data-url') || '/Studio/TipoReembolso/Sobre') + '?numero=' + encodeURIComponent(numero);
        document.getElementById('trSobreT').textContent = numero;
        document.getElementById('trSobrePagina').href = url;
        cuerpo.innerHTML = '<div class="tr-vacio">Cargando el sobre…</div>';
        abrir(p, desde);
        history.replaceState(null, '', volver + '#sobre=' + encodeURIComponent(numero));
        fetch(url + '&parcial=true&volver=' + encodeURIComponent(volver), { credentials: 'same-origin', cache: 'no-store' })
            .then(function (r) { if (!r.ok) throw new Error(r.status); return r.text(); })
            .then(function (html) { cuerpo.innerHTML = html; })
            .catch(function () { cuerpo.innerHTML = '<div class="tr-vacio">No se pudo traer el sobre. <a href="' + url + '">Ábrelo en su página</a>.</div>'; });
        return true;
    }

    document.addEventListener('click', function (e) {
        if (!e.target.closest) return;
        var a = e.target.closest('[data-tr-abrir]');
        if (a) { abrir(document.getElementById(a.getAttribute('data-tr-abrir')), a); return; }
        var s = e.target.closest('[data-tr-sobre]');
        if (s && !e.ctrlKey && !e.metaKey && !e.shiftKey && e.button === 0) {
            if (sobre(s.getAttribute('data-tr-sobre'), s)) e.preventDefault();
            return;
        }
        var c = e.target.closest('[data-tr-cerrar]');
        if (c) { cerrar(c.closest('.hp')); }
    });

    document.addEventListener('keydown', function (e) {
        if (e.key !== 'Escape') return;
        document.querySelectorAll('.hp.is-abierto').forEach(function (p) { cerrar(p); });
    });

    // CSV o vista: el archivo solo se pide si se elige CSV.
    document.addEventListener('change', function (e) {
        var r = e.target.closest && e.target.closest('[data-tr-csv]');
        if (!r) return;
        var f = document.getElementById('trCsv');
        if (f) { f.disabled = r.getAttribute('data-tr-csv') !== '1'; if (!f.disabled) f.focus(); }
    });

    // Armar una regla: cada condición muestra solo el campo de su tipo (los demás van apagados y no se envían).
    function condicion(sel) {
        var caja = document.querySelector('[data-tr-valores="' + sel.getAttribute('data-tr-cond') + '"]');
        if (!caja) return;
        caja.querySelectorAll('[data-para]').forEach(function (c) {
            var si = c.getAttribute('data-para') === sel.value;
            c.hidden = !si; c.disabled = !si;
        });
    }
    document.querySelectorAll('[data-tr-cond]').forEach(function (s) {
        condicion(s);
        s.addEventListener('change', function () { condicion(s); var v = document.querySelector('[data-tr-valores="' + s.getAttribute('data-tr-cond') + '"] [data-para]:not([hidden])'); if (v) v.focus(); });
    });

    // Reabrir el sobre tras volver de recalificar o revisar.
    var m = /^#sobre=(.+)$/.exec(location.hash);
    if (m) sobre(decodeURIComponent(m[1]), null);

    // Avance de la corrida en curso.
    var av = document.getElementById('trAvance');
    if (av && av.getAttribute('data-corriendo') === '1') {
        var t = setInterval(function () {
            fetch(av.getAttribute('data-url'), { credentials: 'same-origin', cache: 'no-store' }).then(function (r) { return r.json(); }).then(function (x) {
                if (x.estado !== 'EnCola' && x.estado !== 'Corriendo') { clearInterval(t); location.reload(); return; }
                var est = document.getElementById('trEstado');
                if (est) est.textContent = 'Corriendo: ' + x.procesados.toLocaleString('es-EC') + ' de ' + x.total.toLocaleString('es-EC');
            }).catch(function () { /* se reintenta en el siguiente ciclo */ });
        }, 5000);
    }

    var rec = document.querySelector('[data-tr-recargar]');
    if (rec) setTimeout(function () { if (!document.querySelector('.hp.is-abierto')) location.reload(); }, (parseInt(rec.getAttribute('data-tr-recargar'), 10) || 10) * 1000);
})();
