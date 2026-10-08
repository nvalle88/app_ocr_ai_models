// Ingreso a Nexus: la cabina que audita un caso (decorativa) y el comportamiento del
// formulario (mostrar la clave, Bloq Mayús, «Validando…» para no enviar dos veces).
(function () {
    var quieto = window.matchMedia('(prefers-reduced-motion: reduce)').matches;

    // ── La cabina: barre la hoja, cita la exclusión y cierra el dictamen, en bucle ──
    var hoja = document.getElementById('hoja');
    if (hoja) {
        var secs = Array.prototype.slice.call(document.querySelectorAll('.sec'));
        var lineas = Array.prototype.slice.call(hoja.querySelectorAll('.ln'));
        var haz = document.getElementById('haz'), cita = document.getElementById('cita');
        var anillo = document.getElementById('anillo'), pct = document.getElementById('pct');
        var porcentaje = function (v) { anillo.style.strokeDashoffset = String(113 - 113 * v / 100); pct.textContent = v + '%'; };
        var final = function () {
            secs.forEach(function (s) { s.className = 'sec ' + s.dataset.fin; });
            cita.classList.add('on'); lineas.forEach(function (l) { l.classList.add('on'); }); porcentaje(94);
        };
        var ciclo = function () {
            secs.forEach(function (s) { s.className = 'sec'; });
            cita.classList.remove('on'); lineas.forEach(function (l) { l.classList.remove('on'); }); porcentaje(0);
            var alto = hoja.offsetHeight, t0 = performance.now(), dur = 2600;
            (function barrer(t) {
                var k = Math.min(1, (t - t0) / dur);
                haz.style.top = (-60 + k * (alto + 60)) + 'px';
                lineas.forEach(function (l) { if (l.offsetTop < k * alto) l.classList.add('on'); });
                if (k > .38) cita.classList.add('on');
                if (k < 1) requestAnimationFrame(barrer); else haz.style.top = '-60px';
            })(t0);
            secs.forEach(function (s, i) {
                setTimeout(function () { s.className = 'sec corre'; }, 500 + i * 520);
                setTimeout(function () { s.className = 'sec ' + s.dataset.fin; porcentaje(Math.round(94 * (i + 1) / secs.length)); }, 900 + i * 520);
            });
        };
        if (quieto || hoja.offsetParent === null) final(); else { ciclo(); setInterval(ciclo, 7200); }

        // La ventana sigue al cursor, apenas.
        var cab = document.getElementById('cabina'), ven = document.getElementById('ventana');
        if (!quieto && window.matchMedia('(min-width: 1181px)').matches) {
            document.addEventListener('mousemove', function (e) {
                var r = cab.getBoundingClientRect();
                var x = (e.clientX - (r.left + r.width / 2)) / innerWidth, y = (e.clientY - (r.top + r.height / 2)) / innerHeight;
                ven.style.transform = 'rotateY(' + (-11 + x * 10).toFixed(2) + 'deg) rotateX(' + (6 - y * 8).toFixed(2) + 'deg)';
            });
        }
    }

    // ── El formulario ──
    var clave = document.getElementById('p');
    var ver = document.getElementById('ver');
    if (ver && clave) {
        ver.addEventListener('click', function () {
            var mostrar = clave.type === 'password';
            clave.type = mostrar ? 'text' : 'password';
            ver.setAttribute('aria-label', mostrar ? 'Ocultar la contraseña' : 'Mostrar la contraseña');
            clave.focus();
        });
    }
    var mayus = document.getElementById('mayus');
    if (mayus && clave) {
        var revisar = function (e) { if (e.getModifierState) mayus.classList.toggle('on', e.getModifierState('CapsLock')); };
        clave.addEventListener('keyup', revisar);
        clave.addEventListener('keydown', revisar);
    }

    // Si el servidor devolvió un error, la tarjeta lo dice con un temblor corto.
    var tarjeta = document.getElementById('tarjeta');
    if (tarjeta && document.querySelector('.ranura.on') && !quieto) tarjeta.classList.add('tiembla');

    // «Validando…»: un segundo clic gastaría otro intento de la cuenta de red.
    var form = document.getElementById('f'), boton = document.getElementById('b'), texto = document.getElementById('bt');
    if (form && boton) {
        form.addEventListener('submit', function (e) {
            if (boton.classList.contains('cargando')) { e.preventDefault(); return; }
            if (!form.checkValidity()) return;
            boton.classList.add('cargando');
            boton.setAttribute('aria-busy', 'true');
            if (texto) texto.textContent = 'Validando…';
        });
    }

    // Al volver con el botón «atrás», el formulario no queda trabado en «Validando…».
    window.addEventListener('pageshow', function () {
        if (boton) { boton.classList.remove('cargando'); boton.removeAttribute('aria-busy'); }
        if (texto) texto.textContent = 'Ingresar';
    });
})();
