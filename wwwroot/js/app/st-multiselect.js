// Selector múltiple de Studio (REQ-046w): convierte un grupo de casillas en un campo compacto.
//
// Lo elegido se ve como etiquetas con su ✕; al hacer clic o escribir se abre la lista agrupada por
// tema, que se filtra con lo que se escribe («dedu» → Deducible). Teclado: flechas para moverse,
// Enter o espacio para marcar, Retroceso con el buscador vacío quita la última, Esc cierra.
//
// Las casillas originales SIGUEN siendo los campos del formulario (ocultas): el envío, el
// atributo form= y los eventos change de la página funcionan igual. Sin JavaScript, se ven ellas.
//
// Uso: <div class="st-multi" data-placeholder="…"> con .st-multi-grupo[data-grupo] > label > input[type=checkbox].
//      StMulti.mejorar(raiz) para lo que se agregue después (el copiloto arma sus respuestas en vivo).
(function () {
    var cuenta = 0;
    var abierto = null;

    function sinTildes(s) {
        return (s || '').normalize('NFD').replace(/[̀-ͯ]/g, '').toLowerCase();
    }

    function crear(tag, clase, texto) {
        var e = document.createElement(tag);
        if (clase) e.className = clase;
        if (texto != null) e.textContent = texto;
        return e;
    }

    function mejorarUno(raiz) {
        if (raiz.classList.contains('is-mejorado')) return;
        var opciones = [];
        raiz.querySelectorAll('.st-multi-grupo').forEach(function (g) {
            g.querySelectorAll('input[type=checkbox]').forEach(function (cb) {
                opciones.push({ cb: cb, grupo: g.getAttribute('data-grupo') || '', nombre: cb.parentNode.textContent.trim() });
            });
        });
        if (!opciones.length) return;
        raiz.classList.add('is-mejorado');

        var id = 'stm' + (++cuenta);
        var caja = crear('div', 'stm');
        var campo = crear('div', 'stm-campo');
        var chips = crear('span', 'stm-chips');
        var buscar = crear('input', 'stm-buscar');
        buscar.type = 'text';
        buscar.autocomplete = 'off';
        buscar.setAttribute('role', 'combobox');
        buscar.setAttribute('aria-expanded', 'false');
        buscar.setAttribute('aria-controls', id);
        buscar.setAttribute('aria-autocomplete', 'list');
        buscar.setAttribute('aria-label', raiz.getAttribute('aria-label') || 'Elegir');
        var flecha = crear('span', 'stm-flecha');
        flecha.innerHTML = '<i class="fa fa-angle-down" aria-hidden="true"></i>';
        campo.appendChild(chips);
        campo.appendChild(buscar);
        campo.appendChild(flecha);

        var lista = crear('div', 'stm-lista');
        lista.id = id;
        lista.setAttribute('role', 'listbox');
        lista.setAttribute('aria-multiselectable', 'true');
        lista.hidden = true;
        var vacio = crear('div', 'stm-vacio');
        vacio.hidden = true;

        var grupos = {};
        opciones.forEach(function (o, i) {
            if (!grupos[o.grupo]) {
                var bloque = crear('div', 'stm-grupo');
                bloque.setAttribute('role', 'group');
                bloque.setAttribute('aria-label', o.grupo);
                bloque.appendChild(crear('div', 'stm-grupo-tit', o.grupo));
                lista.appendChild(bloque);
                grupos[o.grupo] = bloque;
            }
            var op = crear('div', 'stm-op');
            op.id = id + '-' + i;
            op.setAttribute('role', 'option');
            // La casilla se dibuja con CSS: el ícono de casilla vacía no existe en todas las
            // versiones de Font Awesome que carga la app (salía un cuadro relleno, como marcado).
            op.appendChild(crear('span', 'stm-check'));
            op.appendChild(crear('span', 'stm-op-txt', o.nombre));
            op.addEventListener('mousedown', function (e) { e.preventDefault(); });   // no le quita el foco al buscador
            op.addEventListener('click', function () { alternar(o); });
            o.op = op;
            // Se busca por el nombre, el tema y las otras palabras con que se dice («doble» → ya pagado).
            o.clave = sinTildes(o.nombre + ' ' + o.grupo + ' ' + (o.cb.getAttribute('data-buscar') || ''));
            grupos[o.grupo].appendChild(op);
        });
        lista.appendChild(vacio);

        caja.appendChild(campo);
        caja.appendChild(lista);
        raiz.insertBefore(caja, raiz.firstChild);

        var placeholder = raiz.getAttribute('data-placeholder') || 'Elegir';
        var activa = -1;

        function visibles() { return opciones.filter(function (o) { return !o.op.hidden; }); }

        function pintar() {
            chips.innerHTML = '';
            opciones.forEach(function (o) {
                o.op.setAttribute('aria-selected', o.cb.checked ? 'true' : 'false');
                o.op.classList.toggle('is-marcada', o.cb.checked);
                if (!o.cb.checked) return;
                var c = crear('span', 'stm-chip');
                c.appendChild(crear('span', null, o.nombre));
                var x = crear('button', 'stm-chip-x');
                x.type = 'button';
                x.setAttribute('aria-label', 'Quitar ' + o.nombre);
                x.innerHTML = '<i class="fa fa-times" aria-hidden="true"></i>';
                x.addEventListener('mousedown', function (e) { e.preventDefault(); });
                x.addEventListener('click', function (e) { e.stopPropagation(); alternar(o); });
                c.appendChild(x);
                chips.appendChild(c);
            });
            var n = opciones.filter(function (o) { return o.cb.checked; }).length;
            buscar.placeholder = n ? 'Agregar otra…' : placeholder;
            caja.classList.toggle('is-con-valor', n > 0);
        }

        function alternar(o) {
            o.cb.checked = !o.cb.checked;
            o.cb.dispatchEvent(new Event('change', { bubbles: true }));
            pintar();
            buscar.focus();
        }

        function filtrar() {
            var q = sinTildes(buscar.value.trim());
            var hay = 0;
            opciones.forEach(function (o) {
                var ve = !q || o.clave.indexOf(q) >= 0;
                o.op.hidden = !ve;
                if (ve) hay++;
            });
            Object.keys(grupos).forEach(function (g) {
                grupos[g].hidden = !grupos[g].querySelector('.stm-op:not([hidden])');
            });
            vacio.hidden = hay > 0;
            vacio.textContent = 'Nada coincide con «' + buscar.value.trim() + '». Elige «Otra cosa» y escríbelo abajo.';
            marcarActiva(hay ? 0 : -1);
        }

        function marcarActiva(i) {
            var vs = visibles();
            opciones.forEach(function (o) { o.op.classList.remove('is-activa'); });
            activa = i;
            if (i >= 0 && vs[i]) {
                vs[i].op.classList.add('is-activa');
                buscar.setAttribute('aria-activedescendant', vs[i].op.id);
                vs[i].op.scrollIntoView({ block: 'nearest' });
            } else buscar.removeAttribute('aria-activedescendant');
        }

        function abrir() {
            if (abierto && abierto !== cerrar) abierto();
            if (!lista.hidden) return;
            lista.hidden = false;
            caja.classList.add('is-abierto');
            buscar.setAttribute('aria-expanded', 'true');
            // Hacia arriba si abajo no cabe (el panel del veredicto va pegado al pie de la pantalla).
            var r = campo.getBoundingClientRect();
            caja.classList.toggle('is-arriba', window.innerHeight - r.bottom < 300 && r.top > window.innerHeight - r.bottom);
            filtrar();
            abierto = cerrar;
        }

        function cerrar() {
            if (lista.hidden) return;
            lista.hidden = true;
            caja.classList.remove('is-abierto');
            buscar.setAttribute('aria-expanded', 'false');
            buscar.value = '';
            if (abierto === cerrar) abierto = null;
        }

        campo.addEventListener('mousedown', function (e) {
            if (e.target === buscar) return;
            e.preventDefault();
            buscar.focus();
            if (lista.hidden) abrir(); else cerrar();
        });
        buscar.addEventListener('focus', abrir);
        buscar.addEventListener('input', function () { if (lista.hidden) abrir(); filtrar(); });
        buscar.addEventListener('blur', function () { setTimeout(cerrar, 120); });
        buscar.addEventListener('keydown', function (e) {
            var vs = visibles();
            if (e.key === 'ArrowDown') { e.preventDefault(); abrir(); marcarActiva(Math.min(activa + 1, vs.length - 1)); }
            else if (e.key === 'ArrowUp') { e.preventDefault(); marcarActiva(Math.max(activa - 1, 0)); }
            else if (e.key === 'Enter' || (e.key === ' ' && !buscar.value)) {
                e.preventDefault();
                if (lista.hidden) { abrir(); return; }
                if (activa >= 0 && vs[activa]) { alternar(vs[activa]); buscar.value = ''; filtrar(); }
            }
            else if (e.key === 'Escape') { if (!lista.hidden) { e.preventDefault(); e.stopPropagation(); cerrar(); } }
            else if (e.key === 'Backspace' && !buscar.value) {
                var marcadas = opciones.filter(function (o) { return o.cb.checked; });
                if (marcadas.length) alternar(marcadas[marcadas.length - 1]);
            }
        });

        // Si la página cambia una casilla por su cuenta (p. ej. al cargar una revisión), se repinta.
        opciones.forEach(function (o) { o.cb.addEventListener('change', pintar); });
        pintar();
    }

    function mejorar(raiz) {
        var r = raiz || document;
        if (r.classList && r.classList.contains('st-multi')) mejorarUno(r);
        r.querySelectorAll('.st-multi').forEach(mejorarUno);
    }

    window.StMulti = { mejorar: mejorar };
    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', function () { mejorar(); });
    else mejorar();
})();
