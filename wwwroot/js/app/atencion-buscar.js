// Atención al cliente — buscar.
// Una búsqueda por nombre se completa por tandas: el servidor devuelve lo que lleva y, mientras queden fichas por revisar,
// deja una marca (data-atn-seguir) con la dirección de la continuación. Aquí se pide sola y se cambia la parte de los
// resultados, hasta que la marca ya no viene. El asesor puede abrir a quien busca sin esperar el final.
(function () {
    'use strict';
    var caja = document.getElementById('atnResultados');
    if (!caja) return;

    function fallo(marca, url) {
        marca.classList.add('is-err');
        var icono = marca.querySelector('.fa');
        if (icono) icono.className = 'fa fa-plug';
        var titulo = marca.querySelector('b');
        if (titulo) titulo.textContent = 'La búsqueda se detuvo: Armonix no respondió';
        var detalle = marca.querySelector('span');
        if (detalle) detalle.textContent = 'Lo que ves es lo que se alcanzó a revisar. No significa que no haya más. ';
        var b = document.createElement('button');
        b.type = 'button';
        b.className = 'atn-btn';
        b.textContent = 'Seguir buscando';
        b.addEventListener('click', function () { b.disabled = true; b.textContent = 'Buscando…'; seguir(url); });
        (detalle || marca).appendChild(b);
    }

    function seguir(url) {
        var marca = caja.querySelector('[data-atn-seguir]');
        if (!url) {
            if (!marca) return;
            url = marca.getAttribute('data-atn-seguir');
        }
        fetch(url, { headers: { 'Accept': 'text/html', 'X-Requested-With': 'XMLHttpRequest' }, credentials: 'same-origin' })
            .then(function (r) {
                if (!r.ok || r.status === 204) throw new Error('HTTP ' + r.status);
                return r.text();
            })
            .then(function (html) {
                // El HTML viene de Nexus (vista Razor, con todo escapado en el servidor).
                caja.innerHTML = html;
                seguir();
            })
            .catch(function () {
                var m = caja.querySelector('[data-atn-seguir]');
                if (m) fallo(m, url);
            });
    }
    seguir();
})();

// Un clic en cualquier parte de la fila abre la ficha (el nombre y «Abrir ficha» ya son enlaces; esto cubre el resto).
(function () {
    'use strict';
    document.addEventListener('click', function (e) {
        var fila = e.target.closest && e.target.closest('tr[data-atn-fila]');
        if (!fila || e.target.closest('a, button, select, input')) return;
        if (window.getSelection && String(window.getSelection())) return;
        window.location.href = fila.getAttribute('data-atn-fila');
    });
})();

// «Otro producto…»: el filtro de los productos menos usados (su valor es la dirección con el filtro aplicado).
document.addEventListener('change', function (e) {
    var s = e.target.closest && e.target.closest('select[data-bq-ir]');
    if (s && s.value) window.location.assign(s.value);
});
