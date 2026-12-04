// =============================================================================
// COMBO MÚLTIPLE (Atención al cliente, dic-2026). Un filtro donde se eligen VARIOS valores escribiendo para buscar:
//   <div class="cmb" data-cmb="ciudad" data-cmb-fuente="/…/TarifarioOpciones?caseCode=…&campo=ciudad" data-cmb-nombre="ciudad">
//     <div class="cmb-caja"><input class="cmb-input" placeholder="…" /></div>
//   </div>
// · Las opciones las busca el SERVIDOR al teclear (fuente + &q=); la respuesta es [{ v, n, d }] (valor, nombre, detalle).
// · Cada elegido es un chip con su <input type="hidden" name="…">: el formulario lo manda como cualquier campo (varios = lista).
// · Recuerda lo último que eligió este asesor en este navegador (localStorage, por campo): sale arriba, «Usados antes»,
//   aunque sea otro cliente u otra atención. Si el navegador no deja guardar, funciona igual sin recordar.
// · Teclado: ↑ ↓ para moverse, Enter elige, Retroceso con la caja vacía quita el último, Esc cierra.
// Se engancha por delegación: sirve para los cajones que llegan después por fetch.
// =============================================================================
(function () {
    'use strict';
    var MAX_RECIENTES = 8, ESPERA = 160;
    var abierto = null, temporizador = null, secuencia = 0;

    function recientes(campo) {
        try { return JSON.parse(localStorage.getItem('atn:cmb:' + campo) || '[]') || []; } catch (e) { return []; }
    }
    function recordar(campo, op) {
        try {
            var l = recientes(campo).filter(function (x) { return x.v !== op.v; });
            l.unshift({ v: op.v, n: op.n, d: op.d || null });
            localStorage.setItem('atn:cmb:' + campo, JSON.stringify(l.slice(0, MAX_RECIENTES)));
        } catch (e) { /* sin almacenamiento: no se recuerda */ }
    }
    function elegidos(cmb) {
        return [].slice.call(cmb.querySelectorAll('input[type=hidden]')).map(function (i) { return i.value; });
    }
    function lista(cmb) {
        var ul = cmb.querySelector('.cmb-lista');
        if (!ul) {
            ul = document.createElement('ul');
            ul.className = 'cmb-lista';
            ul.setAttribute('role', 'listbox');
            ul.id = 'cmb-' + Math.random().toString(36).slice(2);
            cmb.appendChild(ul);
            var inp = cmb.querySelector('.cmb-input');
            inp.setAttribute('role', 'combobox');
            inp.setAttribute('aria-controls', ul.id);
            inp.setAttribute('aria-autocomplete', 'list');
        }
        return ul;
    }
    function cerrar() {
        // La lista que todavía viene en camino ya no se pinta: elegir y Enter de inmediato (= Buscar) dejaba la lista abierta
        // encima de los resultados cuando llegaba después.
        secuencia++;
        clearTimeout(temporizador);
        if (!abierto) return;
        var ul = abierto.querySelector('.cmb-lista');
        if (ul) ul.hidden = true;
        abierto.classList.remove('is-abierto');
        abierto.querySelector('.cmb-input').setAttribute('aria-expanded', 'false');
        abierto = null;
    }
    function item(op, sel) {
        var li = document.createElement('li');
        li.className = 'cmb-op';
        li.setAttribute('role', 'option');
        li.setAttribute('aria-selected', sel ? 'true' : 'false');
        li.dataset.v = op.v; li.dataset.n = op.n; if (op.d) li.dataset.d = op.d;
        var b = document.createElement('span'); b.className = 'cmb-op-n'; b.textContent = op.n; li.appendChild(b);
        if (op.d) { var d = document.createElement('small'); d.textContent = op.d; li.appendChild(d); }
        if (sel) { var c = document.createElement('i'); c.className = 'fa fa-check'; c.setAttribute('aria-hidden', 'true'); li.appendChild(c); }
        return li;
    }
    function titulo(texto) {
        var li = document.createElement('li'); li.className = 'cmb-tit'; li.setAttribute('role', 'presentation'); li.textContent = texto; return li;
    }
    function pintar(cmb, ops, q) {
        var ul = lista(cmb), ya = elegidos(cmb);
        ul.innerHTML = '';
        var rec = q ? [] : recientes(cmb.dataset.cmb), vistos = {};
        if (rec.length) {
            ul.appendChild(titulo('Usados antes'));
            rec.forEach(function (o) { vistos[o.v] = 1; ul.appendChild(item(o, ya.indexOf(o.v) >= 0)); });
        }
        var resto = (ops || []).filter(function (o) { return !vistos[o.v]; });
        if (resto.length) {
            if (rec.length) ul.appendChild(titulo('Todos'));
            resto.forEach(function (o) { ul.appendChild(item(o, ya.indexOf(o.v) >= 0)); });
        }
        if (!rec.length && !resto.length) {
            var li = document.createElement('li'); li.className = 'cmb-nada';
            li.textContent = ops === null ? 'No se pudieron leer las opciones.' : q ? 'Nada con «' + q + '».' : 'Escribe para buscar.';
            ul.appendChild(li);
        }
        ul.hidden = false;
        cmb.classList.add('is-abierto');
        cmb.querySelector('.cmb-input').setAttribute('aria-expanded', 'true');
        abierto = cmb;
        cmb.dataset.cmbQ = q;
        var primero = ul.querySelector('.cmb-op'); if (primero) marcar(cmb, primero);
    }
    // Enter antes de que llegara la lista de lo escrito: se pide ESE texto aparte y se elige su primera opción; de la caja se
    // quita solo ese texto (el asesor pudo seguir escribiendo la siguiente: «quit⏎guaya⏎» deja Quito y Guayaquil).
    function elegirAlLlegar(cmb, escrito) {
        var inp = cmb.querySelector('.cmb-input');
        // Lo de los Enter anteriores que todavía no llegan va delante en la caja: no es parte de este.
        var pend = cmb.cmbPend || (cmb.cmbPend = []), texto = escrito;
        pend.forEach(function (p) { if (texto.indexOf(p) === 0) texto = texto.slice(p.length).replace(/^\s+/, ''); });
        if (!texto) return;
        pend.push(texto);
        var listo = function () { var i = pend.indexOf(texto); if (i >= 0) pend.splice(i, 1); };
        var promesas = cmb.cmbPromesas || (cmb.cmbPromesas = []);
        var p = fetch(cmb.dataset.cmbFuente + '&q=' + encodeURIComponent(texto), { credentials: 'same-origin', headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (r) { if (r.redirected || r.status !== 200) throw 0; return r.json(); })
            .then(function (ops) {
                listo();
                if (!ops || !ops.length) return;   // nada con ese texto: queda escrito, la lista lo dice
                chip(cmb, ops[0]); recordar(cmb.dataset.cmb, ops[0]);
                var k = inp.value.indexOf(texto);   // pueden llegar en otro orden: se quita donde esté
                if (k >= 0) inp.value = (inp.value.slice(0, k) + inp.value.slice(k + texto.length)).replace(/^\s+/, '');
                if (document.activeElement === inp) buscar(cmb);
            })
            .catch(listo);
        promesas.push(p);
        p.then(function () { var i = promesas.indexOf(p); if (i >= 0) promesas.splice(i, 1); });
        return p;
    }
    // Antes de mandar el formulario: lo que quedó escrito sin Enter se elige igual, y se espera a lo que todavía no llega (el asesor
    // escribe «G40⏎» y pulsa Revisar en el mismo segundo: sin esperar, la búsqueda salía sin diagnósticos). Lo usa atencion-cajones.js.
    window.ComboMultiple = {
        listo: function (form) {
            var todas = [];
            [].slice.call(form.querySelectorAll('.cmb')).forEach(function (cmb) {
                var escrito = cmb.querySelector('.cmb-input').value.trim();
                if (escrito) elegirAlLlegar(cmb, escrito);
                todas = todas.concat(cmb.cmbPromesas || []);
            });
            if (abierto) cerrar();
            return Promise.all(todas.map(function (p) { return p.catch(function () { }); }));
        },
        // Pone un valor en el combo desde fuera (una sugerencia de los resultados: «Sumar Guayaquil»). Devuelve si lo encontró.
        sumar: function (form, clave, op) {
            var cmb = form.querySelector('.cmb[data-cmb="' + clave + '"]');
            if (!cmb) return false;
            chip(cmb, op); recordar(clave, op);
            return true;
        }
    };
    function marcar(cmb, li) {
        [].slice.call(cmb.querySelectorAll('.cmb-op.is-act')).forEach(function (x) { x.classList.remove('is-act'); });
        if (!li) return;
        li.classList.add('is-act');
        li.id = li.id || ('cmbo-' + Math.random().toString(36).slice(2));
        cmb.querySelector('.cmb-input').setAttribute('aria-activedescendant', li.id);
        li.scrollIntoView({ block: 'nearest' });
    }
    function buscar(cmb) {
        var q = cmb.querySelector('.cmb-input').value.trim(), mio = ++secuencia;
        var url = cmb.dataset.cmbFuente + '&q=' + encodeURIComponent(q);
        fetch(url, { credentials: 'same-origin', headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (r) { if (r.redirected || r.status !== 200) throw 0; return r.json(); })
            .then(function (ops) { if (mio === secuencia && document.activeElement === cmb.querySelector('.cmb-input')) pintar(cmb, ops, q); })
            .catch(function () { if (mio === secuencia) pintar(cmb, null, q); });
    }
    function chip(cmb, op) {
        if (elegidos(cmb).indexOf(op.v) >= 0) return;
        var s = document.createElement('span'); s.className = 'cmb-chip'; s.title = op.d ? op.n + ' · ' + op.d : op.n;
        var t = document.createElement('span'); t.textContent = op.n; s.appendChild(t);
        var h = document.createElement('input'); h.type = 'hidden'; h.name = cmb.dataset.cmbNombre; h.value = op.v; s.appendChild(h);
        var x = document.createElement('button'); x.type = 'button'; x.className = 'cmb-quitar'; x.setAttribute('aria-label', 'Quitar ' + op.n);
        x.innerHTML = '<i class="fa fa-times" aria-hidden="true"></i>'; s.appendChild(x);
        cmb.querySelector('.cmb-caja').insertBefore(s, cmb.querySelector('.cmb-input'));
        cuenta(cmb);
    }
    function cuenta(cmb) { cmb.classList.toggle('con-valor', elegidos(cmb).length > 0); }
    function alternar(cmb, li) {
        var op = { v: li.dataset.v, n: li.dataset.n, d: li.dataset.d };
        var h = [].slice.call(cmb.querySelectorAll('input[type=hidden]')).filter(function (i) { return i.value === op.v; })[0];
        if (h) { h.closest('.cmb-chip').remove(); cuenta(cmb); }
        else { chip(cmb, op); recordar(cmb.dataset.cmb, op); }
        var inp = cmb.querySelector('.cmb-input');
        inp.value = '';
        inp.focus();
        buscar(cmb);
    }

    document.addEventListener('focusin', function (e) {
        var inp = e.target.closest && e.target.closest('.cmb-input');
        if (!inp) { if (abierto && !abierto.contains(e.target)) cerrar(); return; }
        var cmb = inp.closest('.cmb');
        if (abierto && abierto !== cmb) cerrar();
        buscar(cmb);
    });
    document.addEventListener('input', function (e) {
        var inp = e.target.closest && e.target.closest('.cmb-input');
        if (!inp) return;
        clearTimeout(temporizador);
        temporizador = setTimeout(function () { buscar(inp.closest('.cmb')); }, ESPERA);
    });
    window.addEventListener('keydown', function (e) {
        var inp = e.target.closest && e.target.closest('.cmb-input');
        if (!inp) return;
        var cmb = inp.closest('.cmb'), ul = cmb.querySelector('.cmb-lista');
        var ops = ul ? [].slice.call(ul.querySelectorAll('.cmb-op')) : [], act = ul ? ul.querySelector('.cmb-op.is-act') : null;
        var i = ops.indexOf(act);
        if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
            e.preventDefault();
            cmb.dataset.cmbFlecha = '1';
            if (!ul || ul.hidden) { buscar(cmb); return; }
            marcar(cmb, ops[Math.max(0, Math.min(ops.length - 1, i + (e.key === 'ArrowDown' ? 1 : -1)))]);
        } else if (e.key === 'Enter') {
            // Enter con algo escrito elige: si la lista que se ve es de lo que está escrito, la marcada; si todavía no llegó (o es
            // de lo escrito antes), la pide ya y elige la primera cuando llegue. Con la caja vacía y sin haber bajado con las flechas
            // por la lista, es «buscar»: manda el formulario (elegir «Pediatría» y Enter otra vez = Buscar).
            e.preventDefault();
            var escrito = inp.value.trim(), flecha = cmb.dataset.cmbFlecha === '1';
            delete cmb.dataset.cmbFlecha;
            if (ul && !ul.hidden && act && cmb.dataset.cmbQ === escrito && (escrito || flecha)) alternar(cmb, act);
            else if (escrito) elegirAlLlegar(cmb, escrito);
            else { var form = inp.form || cmb.closest('form'); cerrar(); if (form) form.requestSubmit ? form.requestSubmit() : form.dispatchEvent(new Event('submit', { cancelable: true, bubbles: true })); }
        } else if (e.key === 'Escape') {
            // Con la lista abierta, Esc cierra SOLO la lista: no llega al cajón (que se cerraría entero).
            if (ul && !ul.hidden) { e.preventDefault(); e.stopPropagation(); cerrar(); }
        } else if (e.key === 'Backspace' && !inp.value) {
            var chips = cmb.querySelectorAll('.cmb-chip');
            if (chips.length) { chips[chips.length - 1].remove(); cuenta(cmb); }
        }
    }, true);   // en captura y en window: antes que el Esc de los cajones (que escuchan en document, también en captura)
    document.addEventListener('mousedown', function (e) {
        var li = e.target.closest && e.target.closest('.cmb-op');
        if (li) { e.preventDefault(); alternar(li.closest('.cmb'), li); return; }
        var q = e.target.closest && e.target.closest('.cmb-quitar');
        if (q) { e.preventDefault(); var cmb = q.closest('.cmb'); q.closest('.cmb-chip').remove(); cuenta(cmb); return; }
        var caja = e.target.closest && e.target.closest('.cmb-caja');
        if (caja && e.target === caja) { e.preventDefault(); caja.querySelector('.cmb-input').focus(); return; }
        if (abierto && !abierto.contains(e.target)) cerrar();
    });
    // Limpiar el formulario quita los chips y deja los iniciales (los del <template class="cmb-inicial">, si el combo trae).
    document.addEventListener('reset', function (e) {
        [].slice.call(e.target.querySelectorAll('.cmb')).forEach(function (cmb) {
            [].slice.call(cmb.querySelectorAll('.cmb-caja .cmb-chip')).forEach(function (c) { c.remove(); });
            var ini = cmb.querySelector('template.cmb-inicial');
            if (ini) cmb.querySelector('.cmb-caja').insertBefore(ini.content.cloneNode(true), cmb.querySelector('.cmb-input'));
            cuenta(cmb);
        });
    });
})();
